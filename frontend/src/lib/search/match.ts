/**
 * What a search query means, for every list in the app.
 *
 * The whole app used to search by lowercasing a field and asking `includes(query)`. That is one
 * contiguous substring of one field, which is not how anybody types a song:
 *
 *   - “best friend with fall out” never matched “Best Friend (with Fall Out Boy)”, because the
 *     bracket sits between the words;
 *   - “juice wrld best friend” never matched anything, because the title and the artist are two
 *     different fields and the query spans both;
 *   - “beyonce” never matched “Beyoncé”.
 *
 * So a query is split into terms, and a row matches when **every** term is found in **any** of its
 * fields, over text folded to letters and digits. Punctuation, brackets, diacritics and term order
 * stop mattering; the terms themselves still have to all be there, so a query keeps narrowing the
 * list as you type.
 *
 * `scoreFields` adds the other half, for the places that show a handful of results rather than the
 * whole filtered list (the command palette): a relevance score, so "the eight results" are the
 * eight *best* ones instead of the first eight in library order.
 */

/**
 * Fold text to the form terms are compared in: lowercase letters and digits, single-spaced.
 *
 * Apostrophes are *removed* rather than spaced, so “Girl's” folds to `girls` and a query without
 * the apostrophe still matches; every other non-alphanumeric run becomes a space. Letters and
 * digits are matched by Unicode class, so non-Latin scripts survive the fold.
 */
export function normalizeForSearch(value: string): string {
  return (
    value
      .normalize('NFD')
      .replace(/[̀-ͯ]/g, '')
      .toLowerCase()
      // A capital sigma's lowercase depends on whether it ends the word, which a query cannot know.
      .replace(/ς/g, 'σ')
      .replace(/['‘’ʼ`´]/g, '')
      .replace(/[^\p{L}\p{N}]+/gu, ' ')
      .trim()
  );
}

/** The terms a candidate has to carry, in any field and any order. `[]` means "no query". */
export function searchTerms(query: string): string[] {
  const normalized = normalizeForSearch(query);
  return normalized.length === 0 ? [] : normalized.split(' ');
}

/** A field's folded text, computed once per row rather than per keystroke. */
export type NormalizedFields = readonly string[];

/** Fold a row's fields for matching. Empty/nullish fields are dropped. */
export function normalizeFields(...fields: (string | null | undefined)[]): string[] {
  const out: string[] = [];
  for (const field of fields) {
    if (!field) continue;
    const normalized = normalizeForSearch(field);
    if (normalized.length > 0) out.push(normalized);
  }
  return out;
}

/** Does `haystack` carry `term` at the start of one of its words? */
function hasWordPrefix(haystack: string, term: string): boolean {
  let from = 0;
  for (;;) {
    const at = haystack.indexOf(term, from);
    if (at < 0) return false;
    if (at === 0 || haystack[at - 1] === ' ') return true;
    from = at + 1;
  }
}

/**
 * Every term present in at least one field.
 *
 * A term matches a field at a word boundary *or* mid-word: someone typing “wrld” should find
 * “Juice WRLD”, and someone typing a fragment they half-remember should still narrow the list.
 * Which of the two it was only changes the ranking (see `scoreFields`), never the answer.
 */
export function matchesTerms(fields: NormalizedFields, terms: readonly string[]): boolean {
  for (const term of terms) {
    let found = false;
    for (const field of fields) {
      if (field.includes(term)) {
        found = true;
        break;
      }
    }
    if (!found) return false;
  }
  return true;
}

/**
 * Relevance, higher is better; `0` means "does not match" (so a caller can score-and-filter in one
 * pass). Fields are weighted by the order they are passed — first field matters most, which for a
 * track is its title.
 *
 * The shape of the score, in order of how much it moves a row:
 *   - the whole query *is* a field (“best friend” typed at 50 Cent's “Best Friend”);
 *   - a field starts with the whole query;
 *   - a field contains the whole query somewhere;
 *   - then per term: which field it landed in, and whether it started a word there.
 *
 * Ties are broken by the caller (`rankBySearch` sorts equal scores by how much text surrounds the
 * match), so the same query always produces the same order.
 */
export function scoreFields(fields: NormalizedFields, terms: readonly string[]): number {
  if (terms.length === 0) return 1;
  if (!matchesTerms(fields, terms)) return 0;

  const phrase = terms.join(' ');
  let score = 1;

  for (let i = 0; i < fields.length; i++) {
    const field = fields[i];
    // Weight by position: title (0) over artist (1) over album (2), and never below 1.
    const weight = Math.max(6 - i * 2, 1);
    if (field === phrase) score += weight * 20;
    else if (hasWordPrefix(field, phrase))
      score += field.startsWith(phrase) ? weight * 8 : weight * 4;
    else if (field.includes(phrase)) score += weight * 2;
  }

  for (const term of terms) {
    let best = 0;
    for (let i = 0; i < fields.length; i++) {
      const field = fields[i];
      if (!field.includes(term)) continue;
      const weight = Math.max(6 - i * 2, 1);
      const hit = field.startsWith(term)
        ? weight * 3
        : hasWordPrefix(field, term)
          ? weight * 2
          : weight;
      if (hit > best) best = hit;
    }
    score += best;
  }

  return score;
}

/** A row paired with the folded fields it is searched by. Build once per dataset, not per keystroke. */
export type SearchEntry<T> = {
  value: T;
  /** Most significant field first. */
  fields: string[];
  /** Every field joined — the cheap "could this match at all" pre-filter. */
  haystack: string;
};

/** Build or retrieve a cached search entry for a single row. */
export function searchEntryFor<T>(
  value: T,
  fieldsOf: (row: T) => (string | null | undefined)[],
  cache?: WeakMap<T & object, SearchEntry<T>>
): SearchEntry<T> {
  if (cache && value !== null && typeof value === 'object') {
    const key = value as T & object;
    const hit = cache.get(key);
    if (hit !== undefined) return hit;
    const fields = normalizeFields(...fieldsOf(value));
    const entry: SearchEntry<T> = { value, fields, haystack: fields.join(' ') };
    cache.set(key, entry);
    return entry;
  }
  const fields = normalizeFields(...fieldsOf(value));
  return { value, fields, haystack: fields.join(' ') };
}

/**
 * Index `rows` for searching, most significant field first.
 *
 * When `cache` is provided, unchanged row objects reuse their previously folded {@link SearchEntry}
 * instead of repeating Unicode normalization.
 */
export function indexForSearch<T>(
  rows: readonly T[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  cache?: WeakMap<T & object, SearchEntry<T>>
): SearchEntry<T>[] {
  return rows.map((value) => searchEntryFor(value, fieldsOf, cache));
}

function matchesHaystack(haystack: string, terms: readonly string[]): boolean {
  for (const term of terms) {
    if (!haystack.includes(term)) return false;
  }
  return true;
}

/**
 * Every row matching `terms`, in index order — what a list filter wants (it shows all of them, so
 * relevance would only shuffle a list the user is reading). `terms` empty returns every row.
 */
export function filterBySearch<T>(index: readonly SearchEntry<T>[], terms: readonly string[]): T[] {
  if (terms.length === 0) return index.map((entry) => entry.value);
  const out: T[] = [];
  for (const entry of index) {
    if (matchesHaystack(entry.haystack, terms)) out.push(entry.value);
  }
  return out;
}

/**
 * Filter `rows` lazily in a single pass, short-circuiting before any normalization when `query`
 * has no terms.
 *
 * When `query` is empty (or contains no searchable terms), `rows` is returned directly without
 * copying or calling `fieldsOf`; callers that sort or mutate the result must copy it first.
 * When `cache` is provided, unchanged row objects reuse their cached {@link SearchEntry}.
 */
export function filterRowsBySearch<T>(
  rows: T[],
  query: string | readonly string[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  cache?: WeakMap<T & object, SearchEntry<T>>
): T[];
export function filterRowsBySearch<T>(
  rows: readonly T[],
  query: string | readonly string[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  cache?: WeakMap<T & object, SearchEntry<T>>
): readonly T[];
export function filterRowsBySearch<T>(
  rows: readonly T[],
  query: string | readonly string[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  cache?: WeakMap<T & object, SearchEntry<T>>
): readonly T[] {
  const terms = typeof query === 'string' ? searchTerms(query) : query;
  if (terms.length === 0) return rows;
  const out: T[] = [];
  for (const row of rows) {
    const entry = searchEntryFor(row, fieldsOf, cache);
    if (matchesHaystack(entry.haystack, terms)) out.push(entry.value);
  }
  return out;
}

export type RankedSearchResult<T> = {
  items: T[];
  totalMatches: number;
};

function clampLimit(limit: number, maxCount: number): number {
  if (!(limit > 0)) return 0;
  return Number.isFinite(limit) ? Math.floor(limit) : maxCount;
}

function rankEntries<T>(
  count: number,
  entryAt: (index: number) => SearchEntry<T>,
  terms: readonly string[],
  cap: number
): RankedSearchResult<T> {
  if (terms.length === 0) return { items: [], totalMatches: 0 };

  if (cap === 0) {
    let totalMatches = 0;
    for (let i = 0; i < count; i++) {
      const entry = entryAt(i);
      // Cheap reject first: the joined haystack rules out most of a library per term.
      if (!matchesHaystack(entry.haystack, terms)) continue;
      if (scoreFields(entry.fields, terms) > 0) totalMatches++;
    }
    return { items: [], totalMatches };
  }

  if (cap >= count) {
    const scored: { value: T; score: number; length: number; order: number }[] = [];
    for (let i = 0; i < count; i++) {
      const entry = entryAt(i);
      // Cheap reject first: the joined haystack rules out most of a library per term.
      if (!matchesHaystack(entry.haystack, terms)) continue;
      const score = scoreFields(entry.fields, terms);
      if (score === 0) continue;
      scored.push({ value: entry.value, score, length: entry.haystack.length, order: i });
    }
    scored.sort((a, b) => b.score - a.score || a.length - b.length || a.order - b.order);
    return {
      items: scored.map((s) => s.value),
      totalMatches: scored.length
    };
  }

  // Bounded top-k buffer ordered by (score desc, length asc, order asc). Because `i` increases
  // monotonically, a new candidate beats an existing entry iff its score is higher or its score
  // ties with a strictly shorter haystack; ties on both always rank after earlier entries.
  let totalMatches = 0;
  const top: { value: T; score: number; length: number }[] = [];
  for (let i = 0; i < count; i++) {
    const entry = entryAt(i);
    // Cheap reject first: the joined haystack rules out most of a library per term.
    if (!matchesHaystack(entry.haystack, terms)) continue;
    const score = scoreFields(entry.fields, terms);
    if (score === 0) continue;
    totalMatches++;
    const length = entry.haystack.length;
    if (top.length === cap) {
      const worst = top[cap - 1];
      if (score < worst.score || (score === worst.score && length >= worst.length)) continue;
    }
    let lo = 0;
    let hi = top.length;
    while (lo < hi) {
      const mid = (lo + hi) >>> 1;
      const item = top[mid];
      if (score > item.score || (score === item.score && length < item.length)) hi = mid;
      else lo = mid + 1;
    }
    const candidate = { value: entry.value, score, length };
    if (top.length < cap) top.push(candidate);
    for (let j = top.length - 1; j > lo; j--) top[j] = top[j - 1];
    top[lo] = candidate;
  }
  return { items: top.map((s) => s.value), totalMatches };
}

/**
 * The best `limit` rows for `terms`, most relevant first.
 *
 * Equal scores fall back to the shorter row (an exact-ish match has less text around it, so “Best
 * Friend” outranks “Best Friend (Remix)”), then to the index order, which keeps the list stable.
 */
export function rankBySearch<T>(
  index: readonly SearchEntry<T>[],
  terms: readonly string[],
  limit: number
): T[] {
  const cap = clampLimit(limit, index.length);
  if (terms.length === 0 || cap === 0) return [];
  return rankEntries(index.length, (i) => index[i], terms, cap).items;
}

/**
 * Return up to `limit` matching rows ranked by relevance, or `rows.slice(0, limit)` when `query`
 * has no terms — without calling `fieldsOf` or normalizing any row on an empty query.
 *
 * When `cache` is provided, unchanged row objects reuse their cached {@link SearchEntry}.
 */
export function rankRowsBySearch<T>(
  rows: readonly T[],
  query: string | readonly string[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  limit: number,
  cache?: WeakMap<T & object, SearchEntry<T>>
): T[] {
  const cap = clampLimit(limit, rows.length);
  if (cap === 0) return [];
  const terms = typeof query === 'string' ? searchTerms(query) : query;
  if (terms.length === 0) return rows.slice(0, cap);
  return rankEntries(rows.length, (i) => searchEntryFor(rows[i], fieldsOf, cache), terms, cap)
    .items;
}

/**
 * Return up to `limit` matching rows ranked by relevance along with the total match count in a
 * single pass. When `query` has no terms, returns `rows.slice(0, limit)` and `rows.length` without
 * calling `fieldsOf` or normalizing any row.
 *
 * When `limit` clamps to `0` on a non-empty query, `items` is empty while `totalMatches` still
 * reports the exact number of matching rows.
 *
 * When `cache` is provided, unchanged row objects reuse their cached {@link SearchEntry}.
 */
export function rankRowsBySearchWithCount<T>(
  rows: readonly T[],
  query: string | readonly string[],
  fieldsOf: (row: T) => (string | null | undefined)[],
  limit: number,
  cache?: WeakMap<T & object, SearchEntry<T>>
): RankedSearchResult<T> {
  const cap = clampLimit(limit, rows.length);
  const terms = typeof query === 'string' ? searchTerms(query) : query;
  if (terms.length === 0) {
    return {
      items: cap === 0 ? [] : rows.slice(0, cap),
      totalMatches: rows.length
    };
  }
  return rankEntries(rows.length, (i) => searchEntryFor(rows[i], fieldsOf, cache), terms, cap);
}

/** Rows an idle warm of the search caches folds per slice. */
export const WARM_SLICE = 300;

/** Runs `fn` when the browser is idle; the returned function cancels it. */
export function scheduleIdle(fn: () => void): () => void {
  if (typeof requestIdleCallback === 'function') {
    const id = requestIdleCallback(fn, { timeout: 200 });
    return () => cancelIdleCallback(id);
  }
  const id = setTimeout(fn, 16);
  return () => clearTimeout(id);
}

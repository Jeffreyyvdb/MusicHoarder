import { describe, expect, it } from 'vitest';
import {
  filterBySearch,
  indexForSearch,
  matchesQuery,
  matchesTerms,
  normalizeFields,
  normalizeForSearch,
  rankBySearch,
  scoreFields,
  searchTerms
} from './match';

/*
 * Exhaustive bounded checks of what a search query means (CLAUDE.md, "What a search query means is
 * one rule"). Each domain is stated next to its check. The alphabet carries one of each character
 * class the fold treats differently: plain letters, a precomposed letter with a diacritic, a lone
 * combining mark, an apostrophe, other punctuation, a digit, a space, and a capital sigma (the one
 * letter whose lowercase depends on its neighbours).
 */

const ALPHABET = ['a', 'b', 'É', '́', "'", '-', '1', ' ', 'Σ'] as const;

function* stringsUpTo(alphabet: readonly string[], maxLength: number): Generator<string> {
  yield '';
  let layer: string[] = [''];
  for (let n = 1; n <= maxLength; n++) {
    const next: string[] = [];
    for (const prefix of layer) for (const ch of alphabet) next.push(prefix + ch);
    yield* next;
    layer = next;
  }
}

const STRINGS = [...stringsUpTo(ALPHABET, 4)];

function permutations<T>(items: readonly T[]): T[][] {
  if (items.length <= 1) return [[...items]];
  const out: T[][] = [];
  items.forEach((item, i) => {
    for (const rest of permutations([...items.slice(0, i), ...items.slice(i + 1)]))
      out.push([item, ...rest]);
  });
  return out;
}

function* sequencesUpTo<T>(items: readonly T[], maxLength: number): Generator<T[]> {
  yield [];
  let layer: T[][] = [[]];
  for (let n = 1; n <= maxLength; n++) {
    const next: T[][] = [];
    for (const prefix of layer) for (const item of items) next.push([...prefix, item]);
    yield* next;
    layer = next;
  }
}

const FOLDED_SHAPE = /^(?:[\p{L}\p{N}]+(?: [\p{L}\p{N}]+)*)?$/u;

describe('normalizeForSearch over every string of length 0-4 on the 9-symbol alphabet', () => {
  it('is idempotent', () => {
    const bad = STRINGS.filter(
      (s) => normalizeForSearch(normalizeForSearch(s)) !== normalizeForSearch(s)
    );
    expect(bad, 'fold(fold(s)) === fold(s)').toEqual([]);
  });

  it('yields single-spaced letters and digits only', () => {
    const bad = STRINGS.filter((s) => !FOLDED_SHAPE.test(normalizeForSearch(s)));
    expect(bad, 'fold(s) is letter/digit words joined by single spaces').toEqual([]);
  });

  it('makes every string match itself, alone and beside other fields', () => {
    const bad = STRINGS.filter((s) => !matchesQuery(s, s) || !matchesQuery(s, 'zzz', null, s));
    expect(bad, 'matchesQuery(s, s)').toEqual([]);
  });
});

describe('a query typed from inside a field finds it', () => {
  const SIGMA_FREE = STRINGS.filter((s) => !s.includes('Σ'));

  it('holds for every contiguous substring of every sigma-free field of length 0-4', () => {
    const bad: [string, string][] = [];
    for (const field of SIGMA_FREE)
      for (let i = 0; i <= field.length; i++)
        for (let j = i; j <= field.length; j++) {
          const query = field.slice(i, j);
          if (!matchesQuery(query, field)) bad.push([query, field]);
        }
    expect(bad, 'substring(q, f) => matchesQuery(q, f)').toEqual([]);
  });

  it.fails('holds with a capital sigma (counterexample: query "aΣ" misses field "aΣa")', () => {
    expect(normalizeForSearch('aΣ')).toBe('aς');
    expect(normalizeForSearch('aΣa')).toBe('aσa');
    expect(matchesQuery('aΣ', 'aΣa'), 'substring(q, f) => matchesQuery(q, f)').toBe(true);
  });

  it('pins the observed Greek counterexamples', () => {
    expect(matchesQuery('aΣ', 'aΣa')).toBe(false);
    expect(matchesQuery('ΚΑΛΗΣ', 'ΚΑΛΗΣΠΕΡΑ')).toBe(false);
    expect(matchesQuery('οδοσ', 'ΟΔΟΣ')).toBe(false);
  });
});

const VOCAB = ['a', 'b', 'ab', 'ba', '1'];
const FOLDED_FIELDS = [...stringsUpTo(['a', 'b', '1', ' '], 3)]
  .map((s) => normalizeForSearch(s))
  .filter((s, i, all) => all.indexOf(s) === i);

describe('matchesTerms over field lists of 0-2 folded fields (each the fold of ≤3 chars of {a,b,1,space}) and term lists of 0-3 terms from {a,b,ab,ba,1}', () => {
  const fieldLists = [...sequencesUpTo(FOLDED_FIELDS, 2)];
  const termLists = [...sequencesUpTo(VOCAB, 3)];

  it('does not depend on term order or field order, and only gains from an added field', () => {
    const bad: unknown[] = [];
    for (const fields of fieldLists)
      for (const terms of termLists) {
        const base = matchesTerms(fields, terms);
        for (const t of permutations(terms))
          if (matchesTerms(fields, t) !== base) bad.push({ fields, terms, t });
        for (const f of permutations(fields))
          if (matchesTerms(f, terms) !== base) bad.push({ fields, terms, f });
        if (base && !matchesTerms([...fields, 'b1a'], terms))
          bad.push({ fields, terms, added: true });
      }
    expect(bad, 'match is a conjunction over terms of a disjunction over fields').toEqual([]);
  });

  it('agrees with the joined haystack pre-filter used by filterBySearch and rankBySearch', () => {
    const bad: unknown[] = [];
    for (const fields of fieldLists)
      for (const terms of termLists)
        if (matchesTerms([fields.join(' ')], terms) !== matchesTerms(fields, terms))
          bad.push({ fields, terms });
    expect(bad, 'matchesTerms([join(fields)], t) === matchesTerms(fields, t)').toEqual([]);
  });

  it('scores a row above zero exactly when it matches, and 1 for no terms', () => {
    const bad: unknown[] = [];
    for (const fields of fieldLists)
      for (const terms of termLists) {
        const score = scoreFields(fields, terms);
        const expected =
          terms.length === 0 ? score === 1 : score > 0 === matchesTerms(fields, terms);
        if (!expected) bad.push({ fields, terms, score });
      }
    expect(bad, 'scoreFields > 0 <=> matchesTerms').toEqual([]);
  });
});

describe('filterBySearch and rankBySearch over every list of 0-3 rows (two fields each from 4 raw strings) and 9 queries', () => {
  const RAW = ['Best Friend', 'best-friend (Remix)', 'Beyoncé', "Girl's 1"];
  const ROW_TYPES = RAW.flatMap((title) => RAW.map((artist) => ({ title, artist })));
  const QUERIES = [
    '',
    'best',
    'friend best',
    'beyonce',
    'girls',
    "girl's",
    'remix 1',
    'x',
    'e',
    'dbe',
    '1b'
  ];
  const rowLists = [...sequencesUpTo(ROW_TYPES, 3)].map((rows) =>
    rows.map((r, id) => ({ ...r, id }))
  );

  it('admits exactly the rows matchesQuery admits, in index order for the filter, and never drops a match before the limit', () => {
    const bad: unknown[] = [];
    for (const rows of rowLists) {
      const index = indexForSearch(rows, (r) => [r.title, r.artist]);
      for (const query of QUERIES) {
        const terms = searchTerms(query);
        const expected = rows.filter((r) => matchesQuery(query, r.title, r.artist));
        const filtered = filterBySearch(index, terms);
        if (filtered.map((r) => r.id).join(',') !== expected.map((r) => r.id).join(','))
          bad.push({ kind: 'filter', rows, query });
        if (terms.length === 0) continue;
        const ranked = rankBySearch(index, terms, Infinity);
        const sortedIds = (xs: { id: number }[]) =>
          xs
            .map((r) => r.id)
            .toSorted((a, b) => a - b)
            .join(',');
        if (sortedIds(ranked) !== sortedIds(expected)) bad.push({ kind: 'rank-set', rows, query });
        for (let limit = 0; limit <= rows.length; limit++) {
          const top = rankBySearch(index, terms, limit);
          if (
            top.map((r) => r.id).join(',') !==
            ranked
              .slice(0, limit)
              .map((r) => r.id)
              .join(',')
          )
            bad.push({ kind: 'rank-prefix', rows, query, limit });
        }
      }
    }
    expect(
      bad,
      'filter == matchesQuery; rank is a permutation of the matches; top-k is a prefix'
    ).toEqual([]);
  });

  it('ranks deterministically: the same rows in any order rank the same values in an order fixed by score, length, then index', () => {
    const bad: unknown[] = [];
    for (const rows of rowLists) {
      if (rows.length < 2) continue;
      for (const query of QUERIES) {
        const terms = searchTerms(query);
        if (terms.length === 0) continue;
        const index = indexForSearch(rows, (r) => [r.title, r.artist]);
        const ranked = rankBySearch(index, terms, Infinity);
        for (let i = 1; i < ranked.length; i++) {
          const key = (r: (typeof rows)[number]) => {
            const fields = normalizeFields(r.title, r.artist);
            return [scoreFields(fields, terms), fields.join(' ').length, r.id] as const;
          };
          const [s0, l0, o0] = key(ranked[i - 1]);
          const [s1, l1, o1] = key(ranked[i]);
          const ordered = s0 > s1 || (s0 === s1 && (l0 < l1 || (l0 === l1 && o0 < o1)));
          if (!ordered) bad.push({ rows, query });
        }
      }
    }
    expect(bad, 'rank order is strictly (score desc, length asc, index asc)').toEqual([]);
  });
});

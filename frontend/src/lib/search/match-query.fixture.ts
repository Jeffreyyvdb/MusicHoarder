import { matchesTerms, normalizeFields, searchTerms } from './match.ts';

/** Fold `fields` and match `query` against them in one call, as the search over a list does in two steps. */
export function matchesQuery(query: string, ...fields: (string | null | undefined)[]): boolean {
  const terms = searchTerms(query);
  return terms.length === 0 || matchesTerms(normalizeFields(...fields), terms);
}

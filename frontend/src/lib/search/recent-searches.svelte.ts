import { SvelteMap } from 'svelte/reactivity';

// What an account searched for lately, shared by the command palette and the Search page. Per
// account: the next one signed in here must not see what this one searched for. Per browser too, a
// convenience, so blocked storage just starts empty.

export const MAX_RECENT = 5;

const lists = new SvelteMap<string, string[]>();

const storageKey = (userId: string) => `mh:palette-recent:${userId}`;

function stored(userId: string): string[] {
  try {
    const raw =
      typeof localStorage === 'undefined' ? null : localStorage.getItem(storageKey(userId));
    const parsed: unknown = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed)
      ? parsed.filter((q): q is string => typeof q === 'string').slice(0, MAX_RECENT)
      : [];
  } catch {
    return [];
  }
}

function save(userId: string, terms: string[]): void {
  lists.set(userId, terms);
  try {
    localStorage.setItem(storageKey(userId), JSON.stringify(terms));
  } catch {
    /* not remembered */
  }
}

export const recentSearches = {
  of: (userId: string): string[] => lists.get(userId) ?? stored(userId),
  remember(userId: string, query: string): void {
    const term = query.trim();
    if (!term) return;
    const others = recentSearches.of(userId).filter((q) => q.toLowerCase() !== term.toLowerCase());
    save(userId, [term, ...others].slice(0, MAX_RECENT));
  },
  clear: (userId: string): void => save(userId, [])
};

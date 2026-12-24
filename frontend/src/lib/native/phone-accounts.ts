/**
 * The accounts whose music this phone may keep. The app files its downloads under a hash, so the page
 * remembers the ids itself: with them it can ask whether an account was deleted, long after its
 * sign-in expired (`#lib/auth/deleted-accounts.ts`).
 */

const KEY = 'mh:phone-accounts';

export function phoneAccounts(): string[] {
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(KEY) ?? '[]');
    return Array.isArray(saved) ? saved.filter((id) => typeof id === 'string') : [];
  } catch {
    return [];
  }
}

function save(ids: string[]): void {
  try {
    localStorage.setItem(KEY, JSON.stringify(ids));
  } catch {
    // No room: the account is remembered the next time it is opened.
  }
}

/** The one opened last is at the end. */
export function rememberPhoneAccount(id: string): void {
  save([...phoneAccounts().filter((other) => other !== id), id]);
}

export function forgetPhoneAccount(id: string): void {
  save(phoneAccounts().filter((other) => other !== id));
}

import { listAccounts, type AccountView } from '#lib/api-client.ts';
import { isAdmin, roleLabel } from '#lib/auth/capabilities.ts';

let accounts = $state<AccountView[] | null>(null);
let error = $state(false);
let loading = $state(false);

let inFlight: Promise<AccountView[] | null> | null = null;
let generation = 0;

function load(): Promise<AccountView[] | null> {
  if (inFlight) return inFlight;

  const runGen = generation;
  loading = true;
  error = false;

  const promise = listAccounts()
    .then((list) => {
      if (runGen !== generation) return null;
      accounts = list;
      error = false;
      return list;
    })
    .catch(() => {
      if (runGen !== generation) return null;
      error = true;
      return null;
    })
    .finally(() => {
      if (runGen === generation) {
        loading = false;
        inFlight = null;
      }
    });

  inFlight = promise;
  return promise;
}

/** Display name for an account row, falling back to its email address. */
export function accountDisplayName(account: Pick<AccountView, 'displayName' | 'email'>): string {
  return account.displayName?.trim() || account.email;
}

/** Subtitle for an account row: omits the role suffix for admin accounts. */
export function accountSubtitle(account: Pick<AccountView, 'email' | 'role'>): string {
  return isAdmin(account) ? account.email : `${account.email} · ${roleLabel(account.role)}`;
}

/** Park the current session and navigate to `/login?switch` to add another account. */
export function startAddAccount(): void {
  // A hard navigation: /login?switch parks this session, then the sign-in reloads the app.
  location.assign('/login?switch');
}

/**
 * Shared single-flight cache of accounts remembered on this device.
 *
 * Read by `AccountPanel`, `AccountSection`, and `ChatsV2` so opening Settings after the account
 * menu (or following a `?account=` chat link) reuses the cached list without a duplicate fetch.
 * Cleared in `signOutAndReset` before soft-navigating to `/login`.
 */
export const deviceAccounts = {
  get accounts(): AccountView[] | null {
    return accounts;
  },

  get error(): boolean {
    return error;
  },

  get loading(): boolean {
    return loading;
  },

  /** First load only. Reads reactive state, so call under `untrack` from an effect. */
  ensureLoaded(): Promise<AccountView[] | null> {
    if (accounts !== null) return Promise.resolve(accounts);
    if (inFlight) return inFlight;
    if (error) return Promise.resolve(null);
    return load();
  },

  /** Retry loading after a failure (or join an in-flight request). */
  retry(): Promise<AccountView[] | null> {
    return load();
  },

  /** Drop cached accounts and ignore any in-flight request started before reset. */
  reset(): void {
    generation += 1;
    inFlight = null;
    accounts = null;
    error = false;
    loading = false;
  }
};

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { AccountView } from '#lib/api-client.ts';
import {
  accountDisplayName,
  accountSubtitle,
  deviceAccounts,
  startAddAccount
} from './device-accounts.svelte.ts';

const ADMIN_ACCOUNT: AccountView = {
  userId: 'admin-1',
  email: 'admin@example.com',
  role: 'Admin',
  displayName: 'Alex Admin',
  isActive: true
};

const MEMBER_ACCOUNT: AccountView = {
  userId: 'member-1',
  email: 'member@example.com',
  role: 'Member',
  displayName: '   ',
  isActive: false
};

const DEMO_ACCOUNT: AccountView = {
  userId: 'demo-1',
  email: 'demo@musichoarder.local',
  role: 'Demo',
  displayName: null,
  isActive: false
};

function accountsResponse(accounts: AccountView[]): Response {
  return new Response(JSON.stringify({ accounts }), { status: 200 });
}

describe('deviceAccounts store', () => {
  beforeEach(() => {
    deviceAccounts.reset();
  });

  afterEach(() => {
    deviceAccounts.reset();
    vi.unstubAllGlobals();
  });

  it('deduplicates concurrent ensureLoaded() calls and serves subsequent calls from cache', async () => {
    const pending = Promise.withResolvers<Response>();
    const fetchMock = vi.fn(() => pending.promise);
    vi.stubGlobal('fetch', fetchMock);

    const first = deviceAccounts.ensureLoaded();
    const second = deviceAccounts.ensureLoaded();

    expect(deviceAccounts.loading).toBe(true);
    expect(deviceAccounts.accounts).toBeNull();
    expect(deviceAccounts.error).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(1);

    pending.resolve(accountsResponse([ADMIN_ACCOUNT, MEMBER_ACCOUNT]));
    const [r1, r2] = await Promise.all([first, second]);

    expect(r1).toEqual([ADMIN_ACCOUNT, MEMBER_ACCOUNT]);
    expect(r2).toEqual([ADMIN_ACCOUNT, MEMBER_ACCOUNT]);
    expect(deviceAccounts.accounts).toEqual([ADMIN_ACCOUNT, MEMBER_ACCOUNT]);
    expect(deviceAccounts.loading).toBe(false);
    expect(deviceAccounts.error).toBe(false);

    // Opening a second surface (e.g. Settings after AccountPanel) issues zero additional requests.
    const cached = await deviceAccounts.ensureLoaded();
    expect(cached).toEqual([ADMIN_ACCOUNT, MEMBER_ACCOUNT]);
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('tracks load failures without refetching on ensureLoaded() and recovers on retry()', async () => {
    const fetchMock = vi
      .fn<() => Promise<Response>>()
      .mockResolvedValueOnce(new Response('', { status: 500 }))
      .mockResolvedValueOnce(accountsResponse([ADMIN_ACCOUNT]));
    vi.stubGlobal('fetch', fetchMock);

    const failed = await deviceAccounts.ensureLoaded();
    expect(failed).toBeNull();
    expect(deviceAccounts.accounts).toBeNull();
    expect(deviceAccounts.error).toBe(true);
    expect(deviceAccounts.loading).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(1);

    // Subsequent ensureLoaded() does not hammer the endpoint while in error state.
    expect(await deviceAccounts.ensureLoaded()).toBeNull();
    expect(fetchMock).toHaveBeenCalledTimes(1);

    // Explicit retry clears the error and populates the cache.
    const recovered = await deviceAccounts.retry();
    expect(recovered).toEqual([ADMIN_ACCOUNT]);
    expect(deviceAccounts.accounts).toEqual([ADMIN_ACCOUNT]);
    expect(deviceAccounts.error).toBe(false);
    expect(deviceAccounts.loading).toBe(false);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });

  it('clears cached state on reset() and ignores stale in-flight responses', async () => {
    const stale = Promise.withResolvers<Response>();
    const fetchMock = vi
      .fn<() => Promise<Response>>()
      .mockReturnValueOnce(stale.promise)
      .mockResolvedValueOnce(accountsResponse([MEMBER_ACCOUNT]));
    vi.stubGlobal('fetch', fetchMock);

    const staleLoad = deviceAccounts.ensureLoaded();
    expect(deviceAccounts.loading).toBe(true);

    // Sign-out resets the cache while the earlier request is still in flight.
    deviceAccounts.reset();
    expect(deviceAccounts.accounts).toBeNull();
    expect(deviceAccounts.error).toBe(false);
    expect(deviceAccounts.loading).toBe(false);

    // Late resolution from the previous session must not repopulate the store.
    stale.resolve(accountsResponse([ADMIN_ACCOUNT]));
    expect(await staleLoad).toBeNull();
    expect(deviceAccounts.accounts).toBeNull();

    // Next session fetches fresh accounts.
    const fresh = await deviceAccounts.ensureLoaded();
    expect(fresh).toEqual([MEMBER_ACCOUNT]);
    expect(deviceAccounts.accounts).toEqual([MEMBER_ACCOUNT]);
    expect(fetchMock).toHaveBeenCalledTimes(2);
  });
});

describe('device-accounts helpers', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('formats display names with trimmed fallback to email', () => {
    expect(accountDisplayName(ADMIN_ACCOUNT)).toBe('Alex Admin');
    expect(accountDisplayName({ displayName: '  Sam  ', email: 'sam@example.com' })).toBe('Sam');
    expect(accountDisplayName(MEMBER_ACCOUNT)).toBe('member@example.com');
    expect(accountDisplayName(DEMO_ACCOUNT)).toBe('demo@musichoarder.local');
  });

  it('omits role suffix for admins and includes role label for non-admins', () => {
    expect(accountSubtitle(ADMIN_ACCOUNT)).toBe('admin@example.com');
    expect(accountSubtitle(MEMBER_ACCOUNT)).toBe('member@example.com · Member');
    expect(accountSubtitle(DEMO_ACCOUNT)).toBe('demo@musichoarder.local · Demo');
  });

  it('navigates to /login?switch via location.assign on startAddAccount()', () => {
    const assign = vi.fn();
    vi.stubGlobal('location', { assign });

    startAddAccount();
    expect(assign).toHaveBeenCalledWith('/login?switch');
  });
});

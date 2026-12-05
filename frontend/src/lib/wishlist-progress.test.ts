import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { WishlistItemStatus } from '#lib/api-client.ts';
import {
  FIRST_SYNC_WAIT_MS,
  hasRequestsInFlight,
  hasSourcesSyncing,
  notifyWishlistActivity,
  onWishlistActivity,
  REQUESTS_POLL_MS,
  watchRequestsInFlight
} from '#lib/wishlist-progress.ts';

const rows = (...statuses: WishlistItemStatus[]) => statuses.map((status) => ({ status }));

describe('hasRequestsInFlight', () => {
  it.each(['Pending', 'Downloading'] as const)('is true while a request is %s', (status) => {
    expect(hasRequestsInFlight(rows('Downloaded', status, 'Failed'))).toBe(true);
  });

  it('keeps refreshing a request waiting for an automatic retry', () => {
    expect(
      hasRequestsInFlight([{ status: 'Failed', nextAttemptAtUtc: '2026-12-03T12:00:00Z' }])
    ).toBe(true);
  });

  it('is false once every request has ended one way or another', () => {
    expect(hasRequestsInFlight(rows('Downloaded', 'Failed', 'NotFound', 'SkippedOwned'))).toBe(
      false
    );
    expect(hasRequestsInFlight([])).toBe(false);
  });
});

describe('hasSourcesSyncing', () => {
  const now = Date.parse('2026-12-02T12:00:00Z');
  const source = (createdAgoMs: number, lastSyncedAtUtc?: string | null) => ({
    createdAtUtc: new Date(now - createdAgoMs).toISOString(),
    lastSyncedAtUtc
  });

  it('is true while a source just added has not finished its first read', () => {
    expect(hasSourcesSyncing([source(1000, '2026-12-01T00:00:00Z'), source(1000)], now)).toBe(true);
    expect(hasSourcesSyncing([source(1000, null)], now)).toBe(true);
  });

  it('is false once every source has been read', () => {
    expect(hasSourcesSyncing([source(1000, '2026-12-02T11:59:59Z')], now)).toBe(false);
    expect(hasSourcesSyncing([], now)).toBe(false);
  });

  it('stops waiting for a first read that has taken too long to be coming', () => {
    expect(hasSourcesSyncing([source(FIRST_SYNC_WAIT_MS + 1)], now)).toBe(false);
  });
});

describe('watchRequestsInFlight', () => {
  type FakeDocument = EventTarget & { visibilityState: 'visible' | 'hidden' };
  let doc: FakeDocument;

  function setVisibility(state: 'visible' | 'hidden') {
    doc.visibilityState = state;
    doc.dispatchEvent(new Event('visibilitychange'));
  }

  beforeEach(() => {
    vi.useFakeTimers();
    doc = Object.assign(new EventTarget(), { visibilityState: 'visible' as const });
    vi.stubGlobal('document', doc);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('reloads on a timer while a request is on its way, and stops when told to', () => {
    const reload = vi.fn();

    const stop = watchRequestsInFlight(true, reload);
    expect(reload).not.toHaveBeenCalled();
    vi.advanceTimersByTime(REQUESTS_POLL_MS * 3);
    expect(reload).toHaveBeenCalledTimes(3);

    stop?.();
    vi.advanceTimersByTime(REQUESTS_POLL_MS * 3);
    expect(reload).toHaveBeenCalledTimes(3);
  });

  it('starts no timer when nothing is on its way', () => {
    const reload = vi.fn();

    expect(watchRequestsInFlight(false, reload)).toBeUndefined();
    vi.advanceTimersByTime(REQUESTS_POLL_MS * 3);
    expect(reload).not.toHaveBeenCalled();
  });

  it('waits while the page is hidden and catches up when it is shown again', () => {
    const reload = vi.fn();

    const stop = watchRequestsInFlight(true, reload);
    setVisibility('hidden');
    vi.advanceTimersByTime(REQUESTS_POLL_MS * 3);
    expect(reload).not.toHaveBeenCalled();

    setVisibility('visible');
    expect(reload).toHaveBeenCalledTimes(1);
    stop?.();
  });

  it('notifies subscribed Wishlist views when activity occurs outside the page', () => {
    const listener = vi.fn();
    const unsub = onWishlistActivity(listener);
    notifyWishlistActivity();
    expect(listener).toHaveBeenCalledTimes(1);
    unsub();
    notifyWishlistActivity();
    expect(listener).toHaveBeenCalledTimes(1);
  });
});

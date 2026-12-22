import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlaylistCollection } from '#lib/api-client.ts';
import {
  collectionKey,
  collectionSubtitle,
  compareCollections,
  createPlaylistExportPoller,
  dedupeCollections,
  PLAYLIST_SYNC_POLL_INTERVAL_MS,
  PLAYLIST_SYNC_POLL_TIMEOUT_MS,
  upsertCollectionSorted
} from '#lib/components/v2/playlist-sync-state.ts';

function makeCollection(overrides: Partial<PlaylistCollection> = {}): PlaylistCollection {
  return {
    id: 1,
    kind: 'Playlist',
    spotifyPlaylistId: 'pl-1',
    name: 'Chill Vibes',
    imageUrl: null,
    ownerName: 'Owner',
    spotifyTrackTotal: 25,
    subscribed: true,
    matchedTrackCount: 10,
    filePath: '/music/Chill Vibes.m3u8',
    lastGeneratedAtUtc: '2026-12-12T10:00:00.000Z',
    ...overrides
  };
}

function createFakeDocument(initialState: DocumentVisibilityState = 'visible') {
  let state: DocumentVisibilityState = initialState;
  const listeners = new Set<() => void>();
  const doc = {
    get visibilityState() {
      return state;
    },
    addEventListener(type: string, fn: () => void) {
      if (type === 'visibilitychange') listeners.add(fn);
    },
    removeEventListener(type: string, fn: () => void) {
      if (type === 'visibilitychange') listeners.delete(fn);
    },
    setVisibility(next: DocumentVisibilityState) {
      state = next;
      for (const fn of [...listeners]) fn();
    },
    listenerCount() {
      return listeners.size;
    }
  };
  return doc;
}

describe('playlist-sync-state helpers', () => {
  it('re-inserts a missing collection in sorted order with LikedSongs first and no duplicates', () => {
    const liked = makeCollection({
      id: 10,
      kind: 'LikedSongs',
      spotifyPlaylistId: null,
      name: 'Liked Songs'
    });
    const alpha = makeCollection({ id: 2, spotifyPlaylistId: 'pl-a', name: 'Ambient' });
    const gamma = makeCollection({ id: 3, spotifyPlaylistId: 'pl-g', name: 'Gym Mix' });
    const beta = makeCollection({
      id: 4,
      spotifyPlaylistId: 'pl-b',
      name: 'beats',
      subscribed: true,
      lastGeneratedAtUtc: null
    });

    // Disconnected Undo: beta was removed from collections, then restored via onSubscribe.
    const restored = upsertCollectionSorted([gamma, alpha], beta);
    expect(restored.map((c) => c.name)).toEqual(['Ambient', 'beats', 'Gym Mix']);

    // Re-inserting Liked Songs places it at index 0 regardless of alphabetical name.
    const withLiked = upsertCollectionSorted(restored, liked);
    expect(withLiked.map((c) => c.name)).toEqual(['Liked Songs', 'Ambient', 'beats', 'Gym Mix']);

    // Updating an existing key never creates duplicate keys.
    const updatedBeta = { ...beta, id: 99, matchedTrackCount: 20 };
    const updated = upsertCollectionSorted(withLiked, updatedBeta);
    expect(updated).toHaveLength(4);
    expect(updated.filter((c) => collectionKey(c) === collectionKey(beta))).toEqual([updatedBeta]);
  });

  it('dedupes collections by (kind, spotifyPlaylistId)', () => {
    const first = makeCollection({ id: 1, spotifyPlaylistId: 'dup', name: 'First' });
    const second = makeCollection({ id: 2, spotifyPlaylistId: 'dup', name: 'Second' });
    expect(dedupeCollections([first, second])).toEqual([first]);
  });

  it('does not show Generating… when Spotify is disconnected', () => {
    const pending = makeCollection({ subscribed: true, lastGeneratedAtUtc: null });
    expect(collectionSubtitle(pending, true)).toBe('Generating…');
    expect(collectionSubtitle(pending, false)).toBe('Will export when Spotify reconnects');
  });

  it('matches localeCompare ordering across LikedSongs, mixed-case, accented, and tied names', () => {
    const items: PlaylistCollection[] = [
      makeCollection({ id: 1, spotifyPlaylistId: 'pl-z', name: 'Éclair' }),
      makeCollection({ id: 2, spotifyPlaylistId: 'pl-b', name: 'eclair' }),
      makeCollection({ id: 3, spotifyPlaylistId: 'pl-a', name: 'eclair' }),
      makeCollection({ id: 4, spotifyPlaylistId: 'pl-c', name: 'Björk' }),
      makeCollection({ id: 5, spotifyPlaylistId: 'pl-d', name: 'bjork' }),
      makeCollection({ id: 6, spotifyPlaylistId: 'pl-e', name: 'Café' }),
      makeCollection({ id: 7, spotifyPlaylistId: 'pl-f', name: 'cafe' }),
      makeCollection({
        id: 8,
        kind: 'LikedSongs',
        spotifyPlaylistId: null,
        name: 'Liked Songs'
      })
    ];
    const inserted = makeCollection({ id: 9, spotifyPlaylistId: 'pl-g', name: 'Alpha' });
    const all = [...items, inserted];

    const expectedByLocaleCompare = [...all].sort((a, b) => {
      const rankDiff = (a.kind === 'LikedSongs' ? 0 : 1) - (b.kind === 'LikedSongs' ? 0 : 1);
      if (rankDiff !== 0) return rankDiff;
      return (
        a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }) ||
        collectionKey(a).localeCompare(collectionKey(b))
      );
    });

    const sortedDirectly = [...all].sort(compareCollections);
    const sortedViaUpsert = upsertCollectionSorted(items, inserted);

    expect(sortedDirectly.map(collectionKey)).toEqual(expectedByLocaleCompare.map(collectionKey));
    expect(sortedViaUpsert.map(collectionKey)).toEqual(expectedByLocaleCompare.map(collectionKey));
  });

  it('uses hoisted Intl.Collator instances instead of String.prototype.localeCompare', () => {
    const items: PlaylistCollection[] = [
      makeCollection({ id: 1, spotifyPlaylistId: 'pl-2', name: 'Café' }),
      makeCollection({ id: 2, spotifyPlaylistId: 'pl-1', name: 'cafe' }),
      makeCollection({ id: 3, spotifyPlaylistId: 'pl-3', name: 'Björk' })
    ];
    const inserted = makeCollection({ id: 4, spotifyPlaylistId: 'pl-4', name: 'Alpha' });

    const localeCompareSpy = vi.spyOn(String.prototype, 'localeCompare');
    try {
      [...items, inserted].sort(compareCollections);
      upsertCollectionSorted(items, inserted);
      expect(localeCompareSpy).not.toHaveBeenCalled();
    } finally {
      localeCompareSpy.mockRestore();
    }
  });
});

describe('createPlaylistExportPoller', () => {
  let fakeDoc: ReturnType<typeof createFakeDocument>;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-12T10:00:00.000Z'));
    fakeDoc = createFakeDocument('visible');
    vi.stubGlobal('document', fakeDoc);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it('polls past 12 seconds and stops early once targeted playlists report a newer timestamp', async () => {
    const triggerMs = Date.now();
    let collections: PlaylistCollection[] = [
      makeCollection({
        id: 1,
        spotifyPlaylistId: 'pl-slow',
        subscribed: true,
        lastGeneratedAtUtc: null
      })
    ];
    let ticks = 0;

    const tick = vi.fn(async () => {
      ticks += 1;
      // Export finishes on tick 4 (20 seconds > 12s).
      if (ticks >= 4) {
        collections = [
          makeCollection({
            id: 1,
            spotifyPlaylistId: 'pl-slow',
            subscribed: true,
            lastGeneratedAtUtc: new Date(triggerMs + 19_000).toISOString()
          })
        ];
      }
      return true;
    });

    const onComplete = vi.fn();
    const onTimeout = vi.fn();
    const poller = createPlaylistExportPoller({
      tick,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date(triggerMs).toISOString(),
      mode: 'subscribe',
      existingCollections: collections
    });

    expect(poller.isPolling()).toBe(true);

    // 15s (3 ticks): still generating.
    await vi.advanceTimersByTimeAsync(15_000);
    expect(tick).toHaveBeenCalledTimes(3);
    expect(onComplete).not.toHaveBeenCalled();
    expect(poller.isPolling()).toBe(true);

    // 20s (4th tick): timestamp is newer than baseline -> completes and stops polling.
    await vi.advanceTimersByTimeAsync(PLAYLIST_SYNC_POLL_INTERVAL_MS);
    expect(tick).toHaveBeenCalledTimes(4);
    expect(onComplete).toHaveBeenCalledWith('subscribe');
    expect(onTimeout).not.toHaveBeenCalled();
    expect(poller.isPolling()).toBe(false);

    // No further ticks after completion.
    await vi.advanceTimersByTimeAsync(30_000);
    expect(tick).toHaveBeenCalledTimes(4);
  });

  it('goes by the server clock when the browser runs ten minutes fast', async () => {
    const serverNow = Date.now() - 10 * 60_000;
    let collections = [makeCollection({ spotifyPlaylistId: 'pl', lastGeneratedAtUtc: null })];
    const onComplete = vi.fn();
    const poller = createPlaylistExportPoller({
      tick: async () => true,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout: vi.fn()
    });
    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date(serverNow).toISOString(),
      mode: 'subscribe',
      existingCollections: collections
    });

    collections = [
      makeCollection({
        spotifyPlaylistId: 'pl',
        lastGeneratedAtUtc: new Date(serverNow + 3_000).toISOString()
      })
    ];
    await vi.advanceTimersByTimeAsync(PLAYLIST_SYNC_POLL_INTERVAL_MS);
    expect(onComplete).toHaveBeenCalledWith('subscribe');
  });

  it('pauses polling while hidden and catches up when visible again', async () => {
    const triggerMs = Date.now();
    let collections = [makeCollection({ spotifyPlaylistId: 'pl-vis', lastGeneratedAtUtc: null })];
    const tick = vi.fn(async () => true);
    const onComplete = vi.fn();
    const onTimeout = vi.fn();

    const poller = createPlaylistExportPoller({
      tick,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date(triggerMs).toISOString(),
      mode: 'regenerate',
      existingCollections: collections
    });

    await vi.advanceTimersByTimeAsync(PLAYLIST_SYNC_POLL_INTERVAL_MS);
    expect(tick).toHaveBeenCalledTimes(1);

    // Hide tab: no ticks fire while hidden.
    fakeDoc.setVisibility('hidden');
    await vi.advanceTimersByTimeAsync(25_000);
    expect(tick).toHaveBeenCalledTimes(1);

    // Return to tab with completed export: catch-up tick runs immediately and finishes.
    collections = [
      makeCollection({
        spotifyPlaylistId: 'pl-vis',
        lastGeneratedAtUtc: new Date(Date.now()).toISOString()
      })
    ];
    fakeDoc.setVisibility('visible');
    await vi.advanceTimersByTimeAsync(0);
    expect(tick).toHaveBeenCalledTimes(2);
    expect(onComplete).toHaveBeenCalledWith('regenerate');
    expect(poller.isPolling()).toBe(false);
  });

  it('transitions to timeout at 120 seconds and stops polling', async () => {
    const triggerMs = Date.now();
    const collections = [
      makeCollection({
        spotifyPlaylistId: 'pl-stuck',
        lastGeneratedAtUtc: new Date(triggerMs - 60_000).toISOString()
      })
    ];
    const tick = vi.fn(async () => true);
    const onComplete = vi.fn();
    const onTimeout = vi.fn();

    const poller = createPlaylistExportPoller({
      tick,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date(triggerMs).toISOString(),
      mode: 'regenerate',
      existingCollections: collections
    });

    await vi.advanceTimersByTimeAsync(
      PLAYLIST_SYNC_POLL_TIMEOUT_MS - PLAYLIST_SYNC_POLL_INTERVAL_MS
    );
    expect(onTimeout).not.toHaveBeenCalled();
    expect(poller.isPolling()).toBe(true);

    await vi.advanceTimersByTimeAsync(PLAYLIST_SYNC_POLL_INTERVAL_MS);
    expect(onTimeout).toHaveBeenCalledTimes(1);
    expect(onComplete).not.toHaveBeenCalled();
    expect(poller.isPolling()).toBe(false);

    const callsAtCap = tick.mock.calls.length;
    await vi.advanceTimersByTimeAsync(30_000);
    expect(tick).toHaveBeenCalledTimes(callsAtCap);
  });

  it('stops polling and cleans up visibility listeners on destroy (unmount)', async () => {
    const collections = [
      makeCollection({ spotifyPlaylistId: 'pl-unmount', lastGeneratedAtUtc: null })
    ];
    const tick = vi.fn(async () => true);
    const poller = createPlaylistExportPoller({
      tick,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete: vi.fn(),
      onTimeout: vi.fn()
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date().toISOString(),
      mode: 'subscribe',
      existingCollections: collections
    });

    expect(fakeDoc.listenerCount()).toBe(1);
    poller.destroy();
    expect(poller.isPolling()).toBe(false);
    expect(fakeDoc.listenerCount()).toBe(0);

    await vi.advanceTimersByTimeAsync(30_000);
    expect(tick).not.toHaveBeenCalled();
  });

  it('stops polling when background tick fails and surfaces error instead of retrying silently', async () => {
    const collections = [makeCollection({ spotifyPlaylistId: 'pl-err', lastGeneratedAtUtc: null })];
    const onComplete = vi.fn();
    const onTimeout = vi.fn();
    let errorBanner: string | null = null;

    const poller = createPlaylistExportPoller({
      tick: async () => {
        // Mirrors load(true) catch block stopping polling and setting an error banner.
        poller.stop();
        errorBanner =
          'Couldn’t refresh playlist status: Network error. Click Refresh to try again.';
        return false;
      },
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date().toISOString(),
      mode: 'subscribe',
      existingCollections: collections
    });

    await vi.advanceTimersByTimeAsync(PLAYLIST_SYNC_POLL_INTERVAL_MS);
    expect(poller.isPolling()).toBe(false);
    expect(errorBanner).toContain('Network error');
    expect(onComplete).not.toHaveBeenCalled();
    expect(onTimeout).not.toHaveBeenCalled();
  });

  it('completes active polling early when a manual Refresh observes updated timestamps', async () => {
    const triggerMs = Date.now();
    let collections = [
      makeCollection({ spotifyPlaylistId: 'pl-manual', lastGeneratedAtUtc: null })
    ];
    const tick = vi.fn(async () => true);
    const onComplete = vi.fn();

    const poller = createPlaylistExportPoller({
      tick,
      getCollections: () => collections,
      isSpotifyConnected: () => true,
      onComplete,
      onTimeout: vi.fn()
    });

    poller.start({
      targetKeys: [collectionKey(collections[0])],
      requestedAtUtc: new Date(triggerMs).toISOString(),
      mode: 'subscribe',
      existingCollections: collections
    });

    // Simulate manual Refresh before the first 5s tick fires.
    collections = [
      makeCollection({
        spotifyPlaylistId: 'pl-manual',
        lastGeneratedAtUtc: new Date(triggerMs + 2_000).toISOString()
      })
    ];
    poller.evaluate(collections, true);

    expect(onComplete).toHaveBeenCalledWith('subscribe');
    expect(poller.isPolling()).toBe(false);

    await vi.advanceTimersByTimeAsync(15_000);
    expect(tick).not.toHaveBeenCalled();
  });
});

describe('PlaylistSyncV2 integration contract', () => {
  const source = readFileSync(join(import.meta.dirname, 'PlaylistSyncV2.svelte'), 'utf8');

  it('removes hardcoded setTimeout polling and uses createPlaylistExportPoller with unmount cleanup', () => {
    expect(source).not.toContain('setTimeout(');
    expect(source).toContain('createPlaylistExportPoller(');
    expect(source).toContain('exportPoller.destroy()');
  });

  it('exposes a read-only Refresh control in both desktop actions and mobile more menu', () => {
    expect(source).toContain('RefreshCw');
    expect(source).toContain('onclick={() => void onRefresh()}');
    expect(source).toContain('onSelect={() => void onRefresh()}');
    expect(source).toContain('Refresh status');
    expect(source).toContain('actions={compact ? undefined : toolbarActions}');
    expect(source).toContain('more={compact ? moreMenuItems : undefined}');
  });

  it('preserves liveAnnouncer channels and surfaces quiet load errors', () => {
    expect(source).toContain("channel: 'playlist-sync-banner'");
    expect(source).toContain("channel: 'playlist-sync-spotify-error'");
    expect(source).toContain('announceChannel="playlist-sync-error"');
    expect(source).toContain('Couldn’t refresh playlist status:');
  });
});

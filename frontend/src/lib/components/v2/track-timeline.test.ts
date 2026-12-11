import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

const fetchSongs = vi.fn();
const fetchSongsIfChanged = vi.fn();
const fetchAlbumsIfChanged = vi.fn();

vi.mock('#lib/api-client.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api-client.ts')>()),
  currentGrantors: () => [],
  fetchAlbums: vi.fn(async () => []),
  fetchAlbumsIfChanged: (...args: unknown[]) => fetchAlbumsIfChanged(...args),
  fetchSongs: (...args: unknown[]) => fetchSongs(...args),
  fetchSongsIfChanged: (...args: unknown[]) => fetchSongsIfChanged(...args),
  hydrateAlbums: (dtos: unknown[]) => dtos,
  openProgressStream: () => () => {}
}));

const COMPONENT_SOURCE = readFileSync(join(import.meta.dirname, 'TrackTimelineV2.svelte'), 'utf8');

const song = (id: number, extra: Record<string, unknown> = {}) => ({
  id,
  fileName: `${id}.mp3`,
  sourcePath: `/src/${id}.mp3`,
  fileSizeBytes: 1024,
  title: `Track ${id}`,
  artist: 'Artist',
  album: 'Album',
  isBuilt: true,
  ...extra
});

const rows = <T>(data: T, etag: string | null) => ({ notModified: false as const, data, etag });
const unchanged = (etag: string) => ({ notModified: true as const, etag });
const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

async function freshStore() {
  const { songsStore } = await import('#lib/stores/songs.svelte.ts');
  return songsStore;
}

describe('TrackTimelineV2 component invariants', () => {
  it('never imports or calls uncached fetchSongs', () => {
    expect(COMPONENT_SOURCE).not.toMatch(/\bfetchSongs\b/);
  });

  it('resolves the track in O(1) from songsStore.songsById', () => {
    expect(COMPONENT_SOURCE).toContain("from '#lib/stores/songs.svelte.ts'");
    expect(COMPONENT_SOURCE).toMatch(/songsStore\.songsById\.get\(songId\)/);
  });

  it('deduplicates cold loads via untracked songsStore.revalidate()', () => {
    expect(COMPONENT_SOURCE).toMatch(/untrack\(\(\)\s*=>\s*\{[\s\S]*?songsStore\.revalidate\(\)/);
  });

  it('refreshes the shared store via silent conditional loadSongs on re-enrich', () => {
    const reenrichBlock = COMPONENT_SOURCE.slice(
      COMPONENT_SOURCE.indexOf('async function handleReenrich'),
      COMPONENT_SOURCE.indexOf('let soulseekConfigured')
    );
    expect(reenrichBlock).toContain('songsStore.loadSongs({ silent: true })');
    expect(reenrichBlock).toContain('loadDetail(song.id)');
  });

  it('reloads only detail (no GET /songs) when queuing a Soulseek upgrade', () => {
    const upgradeBlock = COMPONENT_SOURCE.slice(
      COMPONENT_SOURCE.indexOf('async function handleFindBetterQuality'),
      COMPONENT_SOURCE.indexOf('const syncBadge')
    );
    expect(upgradeBlock).toContain('loadDetail(song.id)');
    expect(upgradeBlock).not.toContain('songsStore.loadSongs');
    expect(upgradeBlock).not.toContain('songsStore.revalidate');
  });

  it('wires LoadErrorState retry to songsStore.loadSongs() and reflects loading state', () => {
    expect(COMPONENT_SOURCE).toContain('songsStore.loadSongs()');
    expect(COMPONENT_SOURCE).toContain('retrying={songsStore.isLoading || !detailLoaded}');
  });
});

describe('TrackTimelineV2 songsStore integration behavior', () => {
  // Each test re-imports the store after vi.resetModules(). The first import transforms the store's
  // whole module graph, which on a busy CI runner took longer than one test's timeout; the timed-out
  // test then kept calling the shared fetch mocks during the next test. Pay for it here instead.
  beforeAll(async () => {
    await freshStore();
  }, 30_000);

  beforeEach(() => {
    vi.resetModules();
    fetchSongs.mockReset();
    fetchSongsIfChanged.mockReset();
    fetchAlbumsIfChanged.mockReset();
    fetchAlbumsIfChanged.mockResolvedValue(rows([], 'a1'));
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('deduplicates a cold load between AppShellV2.ensureLoaded() and TrackTimelineV2.revalidate()', async () => {
    let resolveSongs: (value: unknown) => void = () => {};
    fetchSongsIfChanged.mockReturnValueOnce(new Promise((r) => (resolveSongs = r)));

    const store = await freshStore();
    // AppShellV2 boots and starts loading the catalog.
    store.ensureLoaded();
    // TrackTimelineV2 mounts concurrently and calls revalidate().
    store.revalidate();

    // Only 1 GET /songs request is issued instead of 2 in parallel.
    expect(fetchSongs).not.toHaveBeenCalled();
    expect(fetchSongsIfChanged).toHaveBeenCalledTimes(1);
    expect(store.loaded).toBe(false);

    resolveSongs(rows([song(1), song(2)], 's1'));
    await flush();

    expect(store.loaded).toBe(true);
    expect(store.songsById.get(2)?.title).toBe('Track 2');
  });

  it('issues 0 GET /songs requests on warm navigation within the 30s revalidation window', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-12-09T12:00:00Z'));

    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(10), song(20)], 's1'));
    const store = await freshStore();
    await store.loadSongs();
    expect(fetchSongsIfChanged).toHaveBeenCalledTimes(1);

    // Warm navigation to /track/20 10 seconds later.
    vi.setSystemTime(new Date('2026-12-09T12:00:10Z'));
    store.revalidate();

    expect(fetchSongsIfChanged).toHaveBeenCalledTimes(1);
    expect(store.songsById.get(20)?.title).toBe('Track 20');
  });

  it('fetches a newly ingested track via one conditional ETag check when missing from a warm store', async () => {
    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(1)], 's1'));
    const store = await freshStore();
    await store.loadSongs();

    expect(store.loaded).toBe(true);
    expect(store.songsById.has(42)).toBe(false);

    // Track 42 was just ingested on the server; conditional check sends ETag 's1' and receives 200.
    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(1), song(42, { title: 'Fresh' })], 's2'));
    await store.loadSongs({ silent: true });

    expect(fetchSongsIfChanged).toHaveBeenLastCalledWith('s1');
    expect(store.songsById.get(42)?.title).toBe('Fresh');

    // A truly missing track costs only a 304 Not Modified with the latest ETag.
    fetchSongsIfChanged.mockResolvedValueOnce(unchanged('s2'));
    await store.loadSongs({ silent: true });

    expect(fetchSongsIfChanged).toHaveBeenLastCalledWith('s2');
    expect(store.songsById.has(999)).toBe(false);
  });

  it('updates songsById via conditional loadSongs({ silent: true }) after re-enrich', async () => {
    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(7, { title: 'Old Title' })], 's1'));
    const store = await freshStore();
    await store.loadSongs();

    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(7, { title: 'Enriched Title' })], 's2'));
    await store.loadSongs({ silent: true });

    expect(fetchSongsIfChanged).toHaveBeenLastCalledWith('s1');
    expect(store.songsById.get(7)?.title).toBe('Enriched Title');
  });

  it('keeps an already-resolved track visible when a silent background refresh fails', async () => {
    fetchSongsIfChanged.mockResolvedValueOnce(rows([song(5, { title: 'Resolved' })], 's1'));
    const store = await freshStore();
    await store.loadSongs();

    fetchSongsIfChanged.mockRejectedValueOnce(new Error('network blip'));
    await store.loadSongs({ silent: true });

    const resolved = store.songsById.get(5) ?? null;
    const loadError = !resolved && store.error ? store.error : null;

    expect(resolved?.title).toBe('Resolved');
    expect(store.error).toBe('network blip');
    expect(loadError).toBeNull();
  });
});

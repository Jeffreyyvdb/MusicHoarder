import * as fc from 'fast-check';
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';

const fetchSongsIfChanged = vi.fn();
const fetchAlbumsIfChanged = vi.fn();
const likeSong = vi.fn();
const unlikeSong = vi.fn();
let onSnapshot: ((snapshot: { built: number; isComplete: boolean }) => void) | null = null;

vi.mock('#lib/api/songs.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/songs.ts')>()),
  currentGrantors: () => [],
  fetchAlbums: vi.fn(async () => []),
  fetchAlbumsIfChanged: (...args: unknown[]) => fetchAlbumsIfChanged(...args),
  fetchSongsIfChanged: (...args: unknown[]) => fetchSongsIfChanged(...args),
  hydrateAlbums: (dtos: unknown[]) => dtos,
  likeSong: (id: number) => likeSong(id),
  unlikeSong: (id: number) => unlikeSong(id)
}));
vi.mock('#lib/api/overview.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/overview.ts')>()),
  openProgressStream: (next: typeof onSnapshot) => {
    onSnapshot = next;
    return () => {};
  }
}));

type Row = { id: number; title: string; playCount?: number; likedAtUtc?: string | null };

let library: Row[] = [];

beforeEach(() => {
  library = [];
  onSnapshot = null;
  fetchSongsIfChanged.mockReset();
  fetchSongsIfChanged.mockImplementation(async () => ({
    notModified: false,
    data: library,
    etag: null
  }));
  fetchAlbumsIfChanged.mockReset();
  fetchAlbumsIfChanged.mockImplementation(async () => ({
    notModified: false,
    data: [],
    etag: null
  }));
  likeSong.mockReset();
  unlikeSong.mockReset();
});

afterEach(() => vi.useRealTimers());

/** A fresh store for each generated case: its state is module state. */
async function freshStore() {
  vi.resetModules();
  const { songsStore } = await import('./songs.svelte.ts');
  return songsStore;
}

const settle = async () => {
  for (let i = 0; i < 20; i++) await Promise.resolve();
};

const rowsOf = (counts: (number | undefined)[]): Row[] =>
  counts.map((playCount, i) =>
    Object.freeze({ id: i + 1, title: `Song ${i + 1}`, playCount, likedAtUtc: null })
  );

const libraryCounts = fc.array(fc.option(fc.integer({ min: 0, max: 50 }), { nil: undefined }), {
  minLength: 1,
  maxLength: 8
});

// Every generated case re-imports the store after vi.resetModules(), so one property is 40 module
// evaluations: under a second here, but past the 5s default on a CI runner that lints, type checks and
// builds beside the tests. The first import also transforms the whole graph, so pay for that up front.
describe('songs store', { timeout: 20_000 }, () => {
  beforeAll(async () => {
    await freshStore();
  }, 30_000);

  it('counts plays beside the rows: the list is never replaced, and each count is the server’s plus the plays noted (dc185c82)', async () => {
    await fc.assert(
      fc.asyncProperty(
        libraryCounts,
        fc.array(fc.integer({ min: 1, max: 12 }), { maxLength: 15 }),
        async (counts, plays) => {
          vi.useFakeTimers();
          library = rowsOf(counts);
          const store = await freshStore();
          await store.loadSongs();
          const rows = store.songs;

          for (const id of plays) {
            store.notePlayed(id);
            expect(store.songs).toBe(rows);
          }
          vi.advanceTimersByTime(1000);

          expect(store.songs).toBe(rows);
          for (const row of rows) {
            const played = plays.filter((id) => id === row.id).length;
            const shown = store.playStatsOf(row).playCount;
            expect(shown).toBe(played > 0 ? (row.playCount ?? 0) + played : row.playCount);
          }
          vi.useRealTimers();
        }
      ),
      { numRuns: 40 }
    );
  });

  it('a like layers beside the rows without replacing the list or editing handed-out rows (14d93876)', async () => {
    const tap = fc.record({ index: fc.nat(), outcome: fc.constantFrom('ok', 'refused') });
    await fc.assert(
      fc.asyncProperty(libraryCounts, fc.array(tap, { maxLength: 10 }), async (counts, taps) => {
        library = rowsOf(counts);
        const refusal = new Error('read-only');
        let refuse = false;
        likeSong.mockImplementation(async () => {
          if (refuse) throw refusal;
          return { likedAtUtc: '2026-09-24T10:00:00Z' };
        });
        unlikeSong.mockImplementation(async () => {
          if (refuse) throw refusal;
          return { likedAtUtc: null };
        });
        const store = await freshStore();
        await store.loadSongs();
        const rows = store.songs;
        const liked = new Map<number, string | null>();

        for (const { index, outcome } of taps) {
          const id = library[index % library.length].id;
          refuse = outcome === 'refused';
          if (refuse) {
            await expect(store.toggleLike(id)).rejects.toBe(refusal);
          } else {
            await store.toggleLike(id);
            liked.set(id, liked.get(id) ? null : '2026-09-24T10:00:00Z');
          }
          expect(store.songs).toBe(rows);
        }

        for (const row of library) {
          expect(row.likedAtUtc).toBeNull();
          expect(store.likedAtOf(row)).toBe(liked.get(row.id) ?? null);
        }
      }),
      { numRuns: 40 }
    );
  });

  it('a page visit reuses a copy under 30 seconds old and refreshes a staler one (04a5a8f5)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.array(fc.integer({ min: 0, max: 45_000 }), { minLength: 1, maxLength: 12 }),
        async (gaps) => {
          vi.useFakeTimers({ toFake: ['Date'] });
          library = rowsOf([1]);
          const store = await freshStore();
          let loadedAt: number | null = null;
          let expected = 0;

          for (const gap of gaps) {
            vi.setSystemTime(Date.now() + gap);
            store.revalidate();
            await settle();
            if (loadedAt === null || Date.now() - loadedAt >= 30_000) {
              expected++;
              loadedAt = Date.now();
            }
            expect(fetchSongsIfChanged).toHaveBeenCalledTimes(expected);
          }
          fetchSongsIfChanged.mockClear();
          vi.useRealTimers();
        }
      ),
      { numRuns: 40 }
    );
  });

  it('the progress stream refetches the library only when the built count moves from where it started (ad8ca43f)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.integer({ min: 0, max: 500 }),
        fc.array(fc.integer({ min: -2, max: 2 }), { maxLength: 6 }),
        async (start, moves) => {
          vi.useFakeTimers();
          const store = await freshStore();
          store.startLive();
          let built = start;
          onSnapshot!({ built, isComplete: false });
          for (const move of moves) {
            built += move;
            onSnapshot!({ built, isComplete: false });
          }
          await vi.advanceTimersByTimeAsync(3000);

          const moved = moves.some((m) => m !== 0);
          expect(fetchSongsIfChanged.mock.calls.length > 0).toBe(moved);
          store.reset();
          fetchSongsIfChanged.mockClear();
          vi.useRealTimers();
        }
      ),
      { numRuns: 40 }
    );
  });

  it('after a sign-out nothing of the previous account is left, and the next one sees only its own rows (#215)', async () => {
    const before = fc.array(
      fc.oneof(
        fc.record({ kind: fc.constant('play' as const), id: fc.integer({ min: 1, max: 8 }) }),
        fc.record({ kind: fc.constant('like' as const), id: fc.integer({ min: 1, max: 8 }) }),
        fc.record({ kind: fc.constant('reload' as const) })
      ),
      { maxLength: 6 }
    );
    await fc.assert(
      fc.asyncProperty(libraryCounts, libraryCounts, before, async (first, second, steps) => {
        likeSong.mockImplementation(async () => ({ likedAtUtc: '2026-09-24T10:00:00Z' }));
        library = rowsOf(first);
        const store = await freshStore();
        await store.loadSongs();
        for (const step of steps) {
          if (step.kind === 'play') store.notePlayed(step.id);
          else if (step.kind === 'like') await store.toggleLike(step.id).catch(() => {});
          else await store.loadSongs({ silent: true });
        }

        store.reset();
        expect(store.songs).toEqual([]);
        expect(store.albums).toEqual([]);
        expect(store.hasLoaded).toBe(false);
        expect(store.playsShown.size).toBe(0);

        const next = rowsOf(second).map((row) => Object.freeze({ ...row, id: row.id + 1000 }));
        library = next;
        await store.loadSongs();
        expect(store.songs).toEqual(next);
        for (const row of next) expect(store.playStatsOf(row).playCount).toBe(row.playCount);
      }),
      { numRuns: 40 }
    );
  });
});

import { describe, expect, it } from 'vitest';
import {
  PLAYBACK_QUEUE_KEY,
  PLAYBACK_SNAPSHOT_KEY,
  createPlaybackSnapshotStore,
  type PlaybackSnapshot,
  type PlaybackSource
} from './player-snapshot.ts';
import type { QueuedBlock } from './player-queue.ts';
import type { PlayerSong } from './stores/player.svelte.ts';

/**
 * The reload snapshot, checked two ways against the real store:
 *
 * 1. Round trip: every snapshot the player can compose (`composePlaybackSnapshot`), over a product
 *    of the values each field can take, reads back from a fresh store over the same storage as
 *    exactly what was written. The parser reads each field on its own, so a product over a few
 *    values per field (including every boundary the parser tests) covers its every branch.
 * 2. Write sequences: every sequence of writes (the same queue array, a new one, a copy of the
 *    same songs, null), reloads, a storage that fills up and frees, and a tab killed after 0..3
 *    storage mutations of a write, to depth 5. After every step a reload reads either nothing or
 *    the last snapshot written, never a mix of two writes; a write of the array already stored
 *    never writes the queue entry.
 */

interface MemoryStorage {
  data: Map<string, string>;
  full: boolean;
  /** Mutations still applied before the tab dies; null while alive. */
  cut: number | null;
  queueWrites: number;
  getItem(key: string): string | null;
  setItem(key: string, value: string): void;
  removeItem(key: string): void;
}

function memoryStorage(): MemoryStorage {
  const s: MemoryStorage = {
    data: new Map(),
    full: false,
    cut: null,
    queueWrites: 0,
    getItem: (key) => s.data.get(key) ?? null,
    setItem(key, value) {
      if (s.cut !== null && s.cut-- <= 0) return;
      if (s.full) throw new DOMException('full', 'QuotaExceededError');
      if (key === PLAYBACK_QUEUE_KEY) s.queueWrites++;
      s.data.set(key, value);
    },
    removeItem(key) {
      if (s.cut !== null && s.cut-- <= 0) return;
      s.data.delete(key);
    }
  };
  return s;
}

const songVariants = (): PlayerSong[] => {
  const out: PlayerSong[] = [];
  for (const coverUrl of [undefined, null, '/c/1']) {
    for (const album of [undefined, null, 'Album']) {
      for (const format of [undefined, null, 'opus']) {
        for (const standIn of [false, true]) {
          out.push({
            id: out.length + 1,
            title: 'T',
            artist: 'A',
            streamUrl: `/api/mh/songs/${out.length + 1}/stream`,
            ...(coverUrl !== undefined ? { coverUrl } : {}),
            ...(album !== undefined ? { album } : {}),
            ...(format !== undefined ? { format } : {}),
            ...(standIn ? { standIn: true } : {})
          });
        }
      }
    }
  }
  return out;
};

const SOURCES: (PlaybackSource | undefined)[] = [
  undefined,
  { label: 'Tracks', href: '/library?view=tracks', shuffleScope: 'library' },
  { label: 'Album', href: '/library?album=a%00b', shuffleScope: 'album:a\u0000b' },
  { label: 'Mix', href: '/playlists/7', shuffleScope: 'playlist:7' },
  { label: 'Clean edits', href: '/clean-edits' }
];

const range = (n: number) => Array.from({ length: n }, (_, k) => k);

function blocksFor(len: number, queueIndex: number): (QueuedBlock | undefined)[] {
  const out: (QueuedBlock | undefined)[] = [undefined];
  for (let from = queueIndex + 1; from < len; from++) {
    for (let end = from + 1; end <= len; end++) out.push({ from, end });
  }
  return out;
}

const STRUCTURES = [1, 2, 3].flatMap((len) =>
  range(len).flatMap((queueIndex) =>
    blocksFor(len, queueIndex).map((queued) => ({ len, queueIndex, queued }))
  )
);

const FIELDS = SOURCES.flatMap((source) =>
  [null, 0, 42].flatMap((radioSeedId) =>
    range(16).flatMap((flags) =>
      [0, 0.5, 1].flatMap((volume) =>
        [0, 1.5, 1e6].map((position) => ({ source, radioSeedId, flags, volume, position }))
      )
    )
  )
);

function* snapshots(): Generator<PlaybackSnapshot> {
  const songs = songVariants().slice(0, 3);
  for (const { len, queueIndex, queued } of STRUCTURES) {
    for (const { source, radioSeedId, flags, volume, position } of FIELDS) {
      yield {
        userId: 'user-1',
        queue: songs.slice(0, len),
        ...(source ? { source } : {}),
        queueIndex,
        position,
        wasPlaying: (flags & 1) !== 0,
        volume,
        radioSeedId,
        radioExhausted: (flags & 2) !== 0,
        shuffle: (flags & 4) !== 0,
        ...(queued ? { queued } : {}),
        miniPlayerDismissed: (flags & 8) !== 0,
        savedAt: 1_790_000_000_000
      };
    }
  }
}

/** A key-order-independent rendering, so two snapshots compare by content. */
function canon(value: unknown): string {
  return JSON.stringify(value, (_, v: unknown) =>
    v && typeof v === 'object' && !Array.isArray(v)
      ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => a.localeCompare(b)))
      : v
  );
}

function reload(storage: MemoryStorage): PlaybackSnapshot | null {
  return createPlaybackSnapshotStore(storage).read();
}

describe('player-snapshot round trip', () => {
  it('reads back exactly what the player wrote, for every composable snapshot in the product', () => {
    let n = 0;
    for (const snapshot of snapshots()) {
      const storage = memoryStorage();
      createPlaybackSnapshotStore(storage).write(snapshot);
      expect(
        reload(storage),
        JSON.stringify({ ...snapshot, queue: snapshot.queue.length })
      ).toEqual(snapshot);
      n++;
    }
    expect(n).toBeGreaterThan(20_000);
  });

  it('keeps every field of every song variant', () => {
    for (const song of songVariants()) {
      const storage = memoryStorage();
      const snapshot: PlaybackSnapshot = {
        userId: 'user-1',
        queue: [song],
        queueIndex: 0,
        position: 0,
        wasPlaying: false,
        volume: 1,
        radioSeedId: null,
        radioExhausted: false,
        shuffle: false,
        miniPlayerDismissed: false,
        savedAt: 0
      };
      createPlaybackSnapshotStore(storage).write(snapshot);
      expect(reload(storage)?.queue[0], JSON.stringify(song)).toEqual(song);
    }
  });

  it.fails('counterexample: a source whose label is blank does not come back, nor its shuffle scope', () => {
    const storage = memoryStorage();
    const snapshot: PlaybackSnapshot = {
      userId: 'user-1',
      queue: songVariants().slice(0, 1),
      source: { label: ' ', href: '/playlists/7', shuffleScope: 'playlist:7' },
      queueIndex: 0,
      position: 0,
      wasPlaying: false,
      volume: 1,
      radioSeedId: null,
      radioExhausted: false,
      shuffle: true,
      miniPlayerDismissed: false,
      savedAt: 0
    };
    createPlaybackSnapshotStore(storage).write(snapshot);
    expect(reload(storage), 'the source survives a reload').toEqual(snapshot);
  });
});

// ── Write sequences ─────────────────────────────────────────────────────────────────────────────

const OPS = [
  'wA1',
  'wA2',
  'wB',
  'wC',
  'wR',
  'wN',
  'full',
  'free',
  'reload',
  'kill0',
  'kill1',
  'kill2',
  'kill3'
] as const;
type Op = (typeof OPS)[number];

function* opSequences(depth: number): Generator<Op[]> {
  if (depth === 0) {
    yield [];
    return;
  }
  for (const prefix of opSequences(depth - 1)) for (const op of OPS) yield [...prefix, op];
}

const base = (queue: PlayerSong[], position: number): PlaybackSnapshot => ({
  userId: 'user-1',
  queue,
  queueIndex: 0,
  position,
  wasPlaying: true,
  volume: 1,
  radioSeedId: null,
  radioExhausted: false,
  shuffle: false,
  miniPlayerDismissed: false,
  savedAt: 0
});

interface Arrays {
  A: PlayerSong[];
  B: PlayerSong[];
  C: PlayerSong[];
  readBack: PlayerSong[] | null;
}

/** The snapshot a write op writes; undefined when the op writes nothing. */
const SNAPSHOT_OF: Record<Op, (arrays: Arrays) => PlaybackSnapshot | null | undefined> = {
  wA1: ({ A }) => base(A, 1),
  wA2: ({ A }) => base(A, 2),
  wB: ({ B }) => base(B, 3),
  wC: ({ C }) => base(C, 4),
  wR: ({ readBack }) => (readBack ? base(readBack, 5) : undefined),
  wN: () => null,
  kill0: ({ B }) => base(B, 6),
  kill1: ({ B }) => base(B, 6),
  kill2: ({ B }) => base(B, 6),
  kill3: ({ B }) => base(B, 6),
  full: () => undefined,
  free: () => undefined,
  reload: () => undefined
};

describe('player-snapshot write sequences', () => {
  // eslint-disable-next-line node/no-process-env -- the deep run (invariants/sliceA/run-deep.sh) sets the depth
  const depth = Number(process.env.SNAPSHOT_INVARIANT_DEPTH ?? 3);
  it(`a reload reads nothing or the last snapshot written, never a mix; depth ${depth}`, () => {
    const songs = songVariants();
    const A = songs.slice(0, 2);
    const B = songs.slice(2, 5);
    const C = A.map((s) => ({ ...s }));
    let n = 0;
    for (const seq of opSequences(depth)) {
      const storage = memoryStorage();
      let store = createPlaybackSnapshotStore(storage);
      let readBack: PlayerSong[] | null = null;
      let lastWritten: PlaybackSnapshot | null = null;
      /** What a reload read after the last step: all a killed write may leave behind instead. */
      let durable: PlaybackSnapshot | null = null;
      for (const [k, op] of seq.entries()) {
        const where = `[${seq.slice(0, k + 1).join(' ')}]`;
        const queueWritesBefore = storage.queueWrites;
        if (op === 'full' || op === 'free') {
          storage.full = op === 'full';
          continue;
        }
        if (op === 'reload') {
          store = createPlaybackSnapshotStore(storage);
          const read = store.read();
          readBack = read?.queue ?? null;
          expect(canon(read), `${where}: a reload reads what was there`).toBe(canon(durable));
          continue;
        }
        const snapshot = SNAPSHOT_OF[op]({ A, B, C, readBack });
        if (snapshot === undefined) continue;
        const killedAfter = op.startsWith('kill') ? Number(op.slice(4)) : null;
        lastWritten = snapshot;
        storage.cut = killedAfter;
        store.write(snapshot);
        storage.cut = null;
        if (killedAfter !== null) {
          store = createPlaybackSnapshotStore(storage);
          const read = store.read();
          readBack = read?.queue ?? null;
          const allowed = [null, lastWritten, durable].map(canon);
          expect(
            allowed,
            `${where}: a killed write leaves the old snapshot, the new, or none`
          ).toContain(canon(read));
          durable = read;
          continue;
        }
        const sameArray = op === 'wA1' || op === 'wA2' ? A : null;
        const read = reload(storage);
        durable = read;
        expect(
          read === null || canon(read) === canon(lastWritten),
          `${where}: a reload reads nothing or the last snapshot written`
        ).toBe(true);
        if (!storage.full && lastWritten !== null) {
          const refusedEarlier = read === null;
          if (refusedEarlier) {
            expect(
              seq.slice(0, k).some((o) => o === 'full' || o.startsWith('kill')),
              `${where}: only a full or killed store ever loses a snapshot`
            ).toBe(true);
          }
        }
        if (sameArray && k > 0 && seq[k - 1] !== 'reload') {
          const prev = seq[k - 1];
          if ((prev === 'wA1' || prev === 'wA2') && !storage.full && read !== null) {
            expect(storage.queueWrites, `${where}: the same array is not written again`).toBe(
              queueWritesBefore
            );
          }
        }
        if (op === 'wR' && seq[k - 1] === 'reload' && !storage.full) {
          expect(storage.queueWrites, `${where}: the queue read back is not written again`).toBe(
            queueWritesBefore
          );
        }
      }
      n++;
    }
    expect(n).toBe(OPS.length ** depth);
  }, 7_200_000);

  it('the storage keys are the two this module names', () => {
    const storage = memoryStorage();
    createPlaybackSnapshotStore(storage).write(base(songVariants().slice(0, 1), 0));
    expect([...storage.data.keys()].sort()).toEqual(
      [PLAYBACK_QUEUE_KEY, PLAYBACK_SNAPSHOT_KEY].sort()
    );
  });
});

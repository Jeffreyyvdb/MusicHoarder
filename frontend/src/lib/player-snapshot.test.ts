import { describe, expect, it, vi } from 'vitest';
import {
  AUTO_RESUME_WINDOW_MS,
  MAX_PERSISTED_QUEUE,
  PERSIST_KEEP_BEHIND,
  PLAYBACK_QUEUE_KEY,
  PLAYBACK_SNAPSHOT_KEY,
  canAutoResume,
  createPlaybackSnapshotStore,
  parseSnapshotQueue,
  parseSnapshotState,
  parseWholeSnapshot,
  type PlaybackSnapshot
} from './player-snapshot';

/**
 * The reload snapshot is the one piece of player state that outlives the document, so what it
 * accepts back is worth pinning: a stored value is trusted only when it is exactly the shape
 * this version writes, the account that wrote it is carried along, and "was playing" only
 * restarts audio when the write is fresh enough to have been a reload rather than a restored tab.
 *
 * It is two entries — the queue, and everything else — so that the position can be written while
 * a song plays without serialising a library-sized queue each time. What that adds to pin: the
 * queue is written once per queue, and the two entries are only ever believed together.
 */

function song(id: number) {
  return {
    id,
    title: `Track ${id}`,
    artist: 'Artist',
    streamUrl: `/api/mh/songs/${id}/stream`,
    coverUrl: null,
    album: 'Album',
    format: 'opus'
  };
}

function snapshot(over: Partial<PlaybackSnapshot> = {}): PlaybackSnapshot {
  return {
    userId: 'user-a',
    queue: [song(1), song(2), song(3)],
    queueIndex: 1,
    position: 42.5,
    wasPlaying: true,
    volume: 0.8,
    radioSeedId: 1,
    radioExhausted: false,
    shuffle: false,
    repeat: 'off',
    miniPlayerDismissed: false,
    savedAt: 1_000_000,
    ...over
  };
}

class MemoryStorage {
  readonly map = new Map<string, string>();
  /** Every key written, in order: what tells a position write from a queue write. */
  readonly writes: string[] = [];
  getItem(key: string) {
    return this.map.get(key) ?? null;
  }
  setItem(key: string, value: string) {
    this.writes.push(key);
    this.map.set(key, value);
  }
  removeItem(key: string) {
    this.map.delete(key);
  }
  /** What a reload does to the tab's storage: nothing. A fresh store has to make sense of it. */
  reloaded() {
    return createPlaybackSnapshotStore(this);
  }
}

/** A storage that takes values up to `limit` characters, like one with a quota. */
class SmallStorage extends MemoryStorage {
  constructor(private readonly limit: number) {
    super();
  }
  override setItem(key: string, value: string) {
    this.writes.push(key);
    if (value.length > this.limit) throw new DOMException('full', 'QuotaExceededError');
    this.map.set(key, value);
  }
}

describe('playback snapshot round-trip', () => {
  it("restores the source's shuffle scope, and drops one it could not have written", () => {
    const storage = new MemoryStorage();
    const source = { label: 'Album', href: '/library?album=a', shuffleScope: 'album:a' as const };
    createPlaybackSnapshotStore(storage).write(snapshot({ source }));
    expect(storage.reloaded().read()?.source).toEqual(source);

    const bad = {
      label: 'Album',
      href: '/x',
      shuffleScope: 'artist:y'
    } as unknown as typeof source;
    createPlaybackSnapshotStore(storage).write(snapshot({ source: bad }));
    expect(storage.reloaded().read()?.source).toEqual({ label: 'Album', href: '/x' });
  });

  it('restores playback without an external source link', () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(
      snapshot({ source: { label: 'External', href: '//example.com' } })
    );
    expect(storage.reloaded().read()?.source).toBeUndefined();
    expect(storage.reloaded().read()?.queueIndex).toBe(1);
  });

  it('keeps the songs added to the queue, and drops a run the queue cannot hold', () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot({ queued: { from: 2, end: 3 } }));
    expect(storage.reloaded().read()?.queued).toEqual({ from: 2, end: 3 });

    const other = new MemoryStorage();
    createPlaybackSnapshotStore(other).write(snapshot({ queued: { from: 2, end: 9 } }));
    expect(other.reloaded().read()?.queued).toBeUndefined();
  });

  it('keeps shuffle, and reads an entry written before it existed as off', () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot({ shuffle: true }));
    expect(storage.reloaded().read()?.shuffle).toBe(true);

    const raw = JSON.parse(storage.map.get(PLAYBACK_SNAPSHOT_KEY)!);
    delete raw.shuffle;
    storage.map.set(PLAYBACK_SNAPSHOT_KEY, JSON.stringify(raw));
    expect(storage.reloaded().read()?.shuffle).toBe(false);
  });

  it('keeps repeat mode, and reads an entry written before it existed as off', () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot({ repeat: 'all' }));
    expect(storage.reloaded().read()?.repeat).toBe('all');

    createPlaybackSnapshotStore(storage).write(snapshot({ repeat: 'one' }));
    expect(storage.reloaded().read()?.repeat).toBe('one');

    const raw = JSON.parse(storage.map.get(PLAYBACK_SNAPSHOT_KEY)!);
    delete raw.repeat;
    storage.map.set(PLAYBACK_SNAPSHOT_KEY, JSON.stringify(raw));
    expect(storage.reloaded().read()?.repeat).toBe('off');
  });

  it('is a no-op without storage and swallows a throwing store', () => {
    const none = createPlaybackSnapshotStore(null);
    expect(none.read()).toBeNull();
    expect(() => none.write(snapshot())).not.toThrow();
    expect(none.needsQueueWrite(snapshot().queue)).toBe(false);

    const broken = createPlaybackSnapshotStore({
      getItem: () => {
        throw new Error('disabled');
      },
      setItem: () => {
        throw new Error('disabled');
      },
      removeItem: () => {
        throw new Error('disabled');
      }
    });
    expect(broken.read()).toBeNull();
    expect(() => broken.write(snapshot())).not.toThrow();
    expect(() => broken.write(null)).not.toThrow();
  });
});

describe('the two entries are only believed together', () => {
  function written() {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot());
    return storage;
  }

  it("a queue from another write never takes this entry's index", () => {
    const storage = written();
    const other = new MemoryStorage();
    createPlaybackSnapshotStore(other).write(snapshot({ queue: [song(7), song(8), song(9)] }));
    // Same length, same shape, a different queue: only the id tells them apart.
    storage.map.set(PLAYBACK_QUEUE_KEY, other.getItem(PLAYBACK_QUEUE_KEY)!);
    expect(storage.reloaded().read()).toBeNull();
  });

  it('a queue the storage has no room for leaves nothing behind, and is not serialised again', () => {
    const storage = new SmallStorage(400);
    const store = createPlaybackSnapshotStore(storage);
    store.write(snapshot({ queue: [song(1)], queueIndex: 0 }));
    expect(storage.reloaded().read()).not.toBeNull();

    const stringify = vi.spyOn(JSON, 'stringify');
    const tooLong = Array.from({ length: 50 }, (_, i) => song(i));
    store.write(snapshot({ queue: tooLong }));
    // Not the queue that was stored before, under this one's index: nothing at all.
    expect(storage.map.size).toBe(0);
    expect(storage.reloaded().read()).toBeNull();

    stringify.mockClear();
    expect(store.needsQueueWrite(tooLong)).toBe(false);
    store.write(snapshot({ queue: tooLong, position: 50 }));
    store.write(snapshot({ queue: tooLong, position: 55 }));
    expect(stringify).not.toHaveBeenCalled();
    expect(storage.map.size).toBe(0);
    stringify.mockRestore();

    // A queue that fits is stored as ever.
    store.write(snapshot({ queue: [song(2)], queueIndex: 0 }));
    expect(storage.reloaded().read()?.queue).toEqual([song(2)]);
  });
});

describe('a snapshot from the version that kept the queue in one entry', () => {
  const whole = () => ({ v: 1, ...snapshot() });

  it('is still restored, so the reload onto this version keeps the music', () => {
    const storage = new MemoryStorage();
    storage.map.set(PLAYBACK_SNAPSHOT_KEY, JSON.stringify(whole()));
    expect(storage.reloaded().read()).toEqual(snapshot());
  });

  it('becomes the two entries at the next write', () => {
    const storage = new MemoryStorage();
    storage.map.set(PLAYBACK_SNAPSHOT_KEY, JSON.stringify(whole()));
    const store = storage.reloaded();
    const restored = store.read()!;

    expect(store.needsQueueWrite(restored.queue)).toBe(true);
    store.write({ ...restored, position: 50 });
    expect(storage.getItem(PLAYBACK_SNAPSHOT_KEY)).not.toContain('Track');
    expect(storage.reloaded().read()).toEqual(snapshot({ position: 50 }));
  });

  it('is rejected unless it is exactly that shape', () => {
    expect(parseWholeSnapshot(JSON.stringify({ ...whole(), queueIndex: 3 }))).toBeNull();
    expect(parseWholeSnapshot(JSON.stringify({ ...whole(), queue: [] }))).toBeNull();
    expect(parseWholeSnapshot(JSON.stringify({ ...whole(), v: 0 }))).toBeNull();
  });
});

describe('the small entry is rejected unless it is exactly the shape written', () => {
  const state = () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot());
    return JSON.parse(storage.getItem(PLAYBACK_SNAPSHOT_KEY)!) as Record<string, unknown>;
  };

  const cases: Array<[string, unknown]> = [
    ['not json', 'nope'],
    ['a different version', { ...state(), v: 3 }],
    ['a missing account', { ...state(), userId: '' }],
    ['no queue named', { ...state(), queueId: '' }],
    ['a queue length that is not a count', { ...state(), queueLength: 0 }],
    ['a negative index', { ...state(), queueIndex: -1 }],
    ['a fractional index', { ...state(), queueIndex: 1.5 }],
    ['a negative position', { ...state(), position: -1 }],
    ['a volume above one', { ...state(), volume: 1.5 }],
    ['a non-boolean playing flag', { ...state(), wasPlaying: 'yes' }],
    ['a stamp that is not a number', { ...state(), savedAt: 'now' }]
  ];

  for (const [label, value] of cases) {
    it(label, () => {
      const raw = typeof value === 'string' ? value : JSON.stringify(value);
      expect(parseSnapshotState(raw)).toBeNull();
    });
  }

  it('an index past the queue is rejected once the queue is known', () => {
    const storage = new MemoryStorage();
    createPlaybackSnapshotStore(storage).write(snapshot());
    // Still the entry of the queue stored beside it; only its index is out of range.
    const own = JSON.parse(storage.getItem(PLAYBACK_SNAPSHOT_KEY)!);
    storage.map.set(PLAYBACK_SNAPSHOT_KEY, JSON.stringify({ ...own, queueIndex: 3 }));
    expect(storage.reloaded().read()).toBeNull();
  });
});

describe('the queue entry is rejected unless every song is one this app wrote', () => {
  const entry = (songs: unknown[]) => JSON.stringify({ id: 'q1', songs });

  const cases: Array<[string, unknown[]]> = [
    ['an empty queue', []],
    [
      'a song with an absolute stream URL',
      [{ ...song(1), streamUrl: 'https://elsewhere.example/1.mp3' }]
    ],
    ['a song without a title', [{ ...song(1), title: undefined }]],
    ['a song whose id is not a number', [{ ...song(1), id: '1' }]],
    ['a song whose format is not a string', [{ ...song(1), format: 7 }]]
  ];

  for (const [label, songs] of cases) {
    it(label, () => expect(parseSnapshotQueue(entry(songs))).toBeNull());
  }

  it('rejects an entry without an id, and one that is not json', () => {
    expect(parseSnapshotQueue(JSON.stringify({ songs: [song(1)] }))).toBeNull();
    expect(parseSnapshotQueue('nope')).toBeNull();
  });

  it('accepts an absent cover, album and format (a queue from before songs carried one)', () => {
    const bare = { id: 1, title: 'T', artist: 'A', streamUrl: '/api/mh/songs/1/stream' };
    expect(parseSnapshotQueue(entry([bare]))?.songs).toEqual([bare]);
  });

  describe('a catalog track', () => {
    const catalog = {
      id: -3135556,
      title: 'Harder, Better, Faster, Stronger',
      artist: 'Daft Punk',
      streamUrl: '/api/mh/api/catalog/full/3135556',
      catalogId: '3135556'
    };

    it('comes back as one, so a reloaded catalog queue still streams from the catalog', () => {
      expect(parseSnapshotQueue(entry([song(1), catalog]))?.songs).toEqual([song(1), catalog]);
    });

    const forged: Array<[string, unknown]> = [
      ['an id that is not digits', { ...catalog, catalogId: '31a' }],
      ['an id that is not a string', { ...catalog, catalogId: 3135556 }],
      ['a player id that is not the catalog id negated', { ...catalog, id: 3135556 }],
      [
        'a stream that is not that track\u2019s',
        { ...catalog, streamUrl: '/api/mh/songs/1/stream' }
      ]
    ];
    for (const [label, song] of forged) {
      it(`is rejected with ${label}`, () => expect(parseSnapshotQueue(entry([song]))).toBeNull());
    }
  });
});

describe('canAutoResume', () => {
  const savedAt = 1_000_000;

  it('resumes right up to the window and not past it', () => {
    expect(canAutoResume(snapshot({ savedAt }), savedAt + AUTO_RESUME_WINDOW_MS)).toBe(true);
    expect(canAutoResume(snapshot({ savedAt }), savedAt + AUTO_RESUME_WINDOW_MS + 1)).toBe(false);
  });

  it('never resumes a paused or dismissed player', () => {
    expect(canAutoResume(snapshot({ savedAt, wasPlaying: false }), savedAt + 1)).toBe(false);
    expect(canAutoResume(snapshot({ savedAt, miniPlayerDismissed: true }), savedAt + 1)).toBe(
      false
    );
  });

  it('treats a stamp from the future as stale rather than fresh', () => {
    expect(canAutoResume(snapshot({ savedAt }), savedAt - 1)).toBe(false);
  });
});

describe('large queue windowing', () => {
  it('windows a 30k-song queue around queueIndex so it fits under a 5 MB storage quota and restores cleanly', () => {
    // 2.6M chars ≈ 5.2 MB UTF-16, matching Chrome/Safari/Firefox sessionStorage limits.
    const storage = new SmallStorage(2_600_000);
    const store = createPlaybackSnapshotStore(storage);
    const bigQueue = Array.from({ length: 30_000 }, (_, i) => song(i + 1));

    store.write(
      snapshot({
        queue: bigQueue,
        queueIndex: 5_000,
        queued: { from: 5_001, end: 5_004 }
      })
    );

    const restored = storage.reloaded().read();
    expect(restored).not.toBeNull();
    expect(restored!.queue).toHaveLength(MAX_PERSISTED_QUEUE);
    expect(restored!.queueIndex).toBe(PERSIST_KEEP_BEHIND);
    expect(restored!.queue[restored!.queueIndex].id).toBe(5_001);
    expect(restored!.queue[0].id).toBe(5_001 - PERSIST_KEEP_BEHIND);
    expect(restored!.queued).toEqual({
      from: PERSIST_KEEP_BEHIND + 1,
      end: PERSIST_KEEP_BEHIND + 4
    });
  });

  it('reuses the stored window across position and track advances inside it, and slides when skipping past it', () => {
    const storage = new MemoryStorage();
    const store = createPlaybackSnapshotStore(storage);
    const bigQueue = Array.from({ length: MAX_PERSISTED_QUEUE + 500 }, (_, i) => song(i + 1));

    store.write(snapshot({ queue: bigQueue, queueIndex: 100, queued: { from: 101, end: 103 } }));
    const queueWritesAfterFirst = storage.writes.filter((k) => k === PLAYBACK_QUEUE_KEY).length;
    expect(queueWritesAfterFirst).toBe(1);
    expect(store.needsQueueWrite(bigQueue, 100)).toBe(false);
    expect(store.needsQueueWrite(bigQueue, 200)).toBe(false);

    // Position update and forward advance within the same window only update the small state entry.
    store.write(
      snapshot({ queue: bigQueue, queueIndex: 101, position: 80, queued: { from: 101, end: 103 } })
    );
    expect(storage.writes.filter((k) => k === PLAYBACK_QUEUE_KEY)).toHaveLength(1);
    const mid = storage.reloaded().read()!;
    expect(mid.queue[mid.queueIndex].id).toBe(102);
    expect(mid.queued).toEqual({
      from: PERSIST_KEEP_BEHIND + 1,
      end: PERSIST_KEEP_BEHIND + 3
    });

    // Skipping near/past the end of the stored window triggers a single window slide.
    const farIndex = bigQueue.length - 10;
    expect(store.needsQueueWrite(bigQueue, farIndex)).toBe(true);
    store.write(snapshot({ queue: bigQueue, queueIndex: farIndex }));
    expect(storage.writes.filter((k) => k === PLAYBACK_QUEUE_KEY)).toHaveLength(2);
    expect(store.needsQueueWrite(bigQueue, farIndex)).toBe(false);

    const endRestored = storage.reloaded().read()!;
    expect(endRestored.queue).toHaveLength(MAX_PERSISTED_QUEUE);
    expect(endRestored.queue[endRestored.queueIndex].id).toBe(bigQueue[farIndex].id);
    expect(endRestored.queue.at(-1)!.id).toBe(bigQueue.at(-1)!.id);
  });

  it('clamps or drops a queued block that extends past or falls outside the persisted window', () => {
    const storage = new MemoryStorage();
    const store = createPlaybackSnapshotStore(storage);
    const bigQueue = Array.from({ length: MAX_PERSISTED_QUEUE + 500 }, (_, i) => song(i + 1));

    // Block starting inside the window and extending beyond its end is clamped to window length.
    store.write(
      snapshot({
        queue: bigQueue,
        queueIndex: 0,
        queued: { from: MAX_PERSISTED_QUEUE - 2, end: MAX_PERSISTED_QUEUE + 10 }
      })
    );
    expect(storage.reloaded().read()?.queued).toEqual({
      from: MAX_PERSISTED_QUEUE - 2,
      end: MAX_PERSISTED_QUEUE
    });

    // Block completely past the window is omitted cleanly.
    const storage2 = new MemoryStorage();
    createPlaybackSnapshotStore(storage2).write(
      snapshot({
        queue: bigQueue,
        queueIndex: 0,
        queued: { from: MAX_PERSISTED_QUEUE + 10, end: MAX_PERSISTED_QUEUE + 20 }
      })
    );
    expect(storage2.reloaded().read()?.queued).toBeUndefined();
  });
});

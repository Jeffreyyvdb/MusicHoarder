import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import {
  PLAYBACK_QUEUE_KEY,
  createPlaybackSnapshotStore,
  type PlaybackSnapshot
} from './player-snapshot.ts';
import type { PlayerSong } from './stores/player.svelte.ts';

class MemoryStorage {
  readonly map = new Map<string, string>();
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
}

const queueOf = (ids: number[]): PlayerSong[] =>
  ids.map((id) => ({
    id,
    title: `Track ${id}`,
    artist: 'Artist',
    streamUrl: `/api/mh/songs/${id}/stream`,
    coverUrl: null,
    album: 'Album'
  }));

/** One write: either a new queue (a pick, a station append) or a change to the rest of the state. */
const step = fc.oneof(
  fc.record({
    kind: fc.constant('queue' as const),
    ids: fc.array(fc.integer({ min: 1, max: 9999 }), { minLength: 1, maxLength: 20 })
  }),
  fc.record({
    kind: fc.constant('state' as const),
    position: fc.double({ min: 0, max: 600, noNaN: true }).map((x) => x + 0),
    wasPlaying: fc.boolean(),
    volume: fc.double({ min: 0, max: 1, noNaN: true }).map((x) => x + 0),
    indexSeed: fc.nat()
  })
);

describe('reload snapshot (eb641f17)', () => {
  it('stores each queue once, and reads back exactly the last snapshot written', async () => {
    await fc.assert(
      fc.property(fc.array(step, { minLength: 1, maxLength: 25 }), (steps) => {
        const storage = new MemoryStorage();
        const store = createPlaybackSnapshotStore(storage);
        let queue: PlayerSong[] | null = null;
        let last: PlaybackSnapshot | null = null;
        let queues = 0;

        for (const s of steps) {
          if (s.kind === 'queue') {
            queue = queueOf(s.ids);
            queues++;
            last = {
              userId: 'user-a',
              queue,
              queueIndex: 0,
              position: 0,
              wasPlaying: true,
              volume: 1,
              radioSeedId: null,
              radioExhausted: false,
              shuffle: false,
              repeat: 'off',
              miniPlayerDismissed: false,
              savedAt: 1_000
            };
          } else {
            if (!queue || !last) continue;
            const before: PlaybackSnapshot = last;
            last = {
              ...before,
              queueIndex: s.indexSeed % queue.length,
              position: s.position,
              wasPlaying: s.wasPlaying,
              volume: s.volume
            };
          }
          store.write(last);
        }

        expect(storage.writes.filter((key) => key === PLAYBACK_QUEUE_KEY)).toHaveLength(queues);
        expect(createPlaybackSnapshotStore(storage).read()).toEqual(last);
      })
    );
  });
});

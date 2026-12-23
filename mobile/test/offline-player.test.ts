import { describe, expect, test } from 'bun:test';
import { OfflinePlayer, playable, shuffled } from '../www/offline-player.js';

const song = (id: number) => ({
  id,
  url: `https://music.example.com/songs/${id}/stream`,
  title: `Song ${id}`,
  artist: 'Artist',
  album: 'Album',
  duration: 200
});

/** The device's player, as far as the page can tell: it keeps a queue and moves on by itself. */
class FakeDevice {
  handlers: Record<string, (data: unknown) => void> = {};
  trail: string[] = [];
  upcoming: string[] = [];
  loadId = 0;
  seq = 0;
  status = 'paused';
  position = 0;
  ended = false;
  expired = false;

  listen(event: string, handler: (data: unknown) => void) {
    this.handlers[event] = handler;
  }
  async call(method: string, options: any = {}): Promise<any> {
    if (method === 'loadTrack') {
      this.trail = [options.url];
      this.upcoming = [];
      this.loadId = options.loadId;
      this.status = options.autoplay ? 'playing' : 'paused';
      this.position = 0;
      this.ended = false;
    }
    if (method === 'setUpcoming' && options.loadId === this.loadId) {
      if (options.at === this.trail.length - 1) {
        this.upcoming = options.items.map((item: { url: string }) => item.url);
      }
    }
    if (method === 'play') this.status = 'playing';
    if (method === 'pause') this.status = 'paused';
    if (method === 'seek') this.position = options.time;
    if (options.seq !== undefined) this.seq = options.seq;
    if (method === 'getState') return this.state();
    if (method === 'ackRemote') return { expired: this.expired };
  }
  state() {
    const { loadId, seq, trail, upcoming, status, position, ended } = this;
    return {
      loadId,
      seq,
      trail: [...trail],
      upcoming: [...upcoming],
      status,
      position,
      ended,
      index: trail.length - 1,
      duration: 200
    };
  }
  report() {
    this.handlers.state?.(this.state());
  }
  /** The song ends with nobody looking. */
  finishSong() {
    const next = this.upcoming.shift();
    if (next) this.trail.push(next);
    else Object.assign(this, { ended: true, status: 'paused' });
  }
  get heard() {
    return Number(/songs\/(\d+)/.exec(this.trail.at(-1) ?? '')?.[1]);
  }
}

function setup() {
  const device = new FakeDevice();
  return { device, player: new OfflinePlayer(device, () => {}) };
}

const songs = Array.from({ length: 150 }, (_, i) => song(i + 1));

describe('OfflinePlayer', () => {
  test('a page that slept through songs shows the one that plays, and tops the device up', () => {
    const { device, player } = setup();
    player.start(songs);
    expect(device.upcoming).toHaveLength(100);
    for (let i = 0; i < 90; i += 1) device.finishSong();
    device.report();
    expect(player.current?.id).toBe(91);
    expect(player.current?.id).toBe(device.heard);
    expect(device.upcoming).toHaveLength(59);
    while (!device.ended) device.finishSong();
    device.report();
    expect(player.current?.id).toBe(150);
    expect(player.playing).toBe(false);
  });

  test('Next and Previous move the device with the page', () => {
    const { device, player } = setup();
    player.start(songs, 5);
    player.next();
    expect([player.current?.id, device.heard]).toEqual([7, 7]);
    player.previous();
    expect(device.heard).toBe(6);
    device.position = 60;
    device.report();
    player.previous();
    expect([device.heard, device.position]).toEqual([6, 0]);
  });

  test('a report from before the last press does not undo it', () => {
    const { device, player } = setup();
    player.start(songs);
    const stale = device.state();
    player.toggle();
    device.handlers.state?.(stale);
    expect(player.playing).toBe(false);
  });

  test('a song that will not play is skipped; when none will, it stops', () => {
    const { device, player } = setup();
    const fail = () =>
      device.handlers.error?.({ loadId: device.loadId, index: device.trail.length - 1 });
    player.start(songs.slice(0, 3));
    fail();
    expect(player.current?.id).toBe(2);
    expect(player.playing).toBe(true);
    fail();
    fail();
    expect(player.current?.id).toBe(3);
    expect(player.playing).toBe(false);
    expect(device.status).toBe('paused');
  });

  test('failed song exposes skipped-track error and clears on reset or new queue', () => {
    const { device, player } = setup();
    const fail = () =>
      device.handlers.error?.({ loadId: device.loadId, index: device.trail.length - 1 });
    player.start(songs.slice(0, 3));
    expect(player.error).toBeNull();

    fail();
    expect(player.current?.id).toBe(2);
    expect(player.error?.kind).toBe('skipped');
    expect(player.error?.song.id).toBe(1);
    expect(player.error?.message).toContain('Song 1');

    // Manual dismissal clears the notice immediately.
    player.clearError();
    expect(player.error).toBeNull();

    // Another skip sets a fresh error; advancing naturally to the next track clears it.
    fail();
    expect(player.error?.kind).toBe('skipped');
    expect(player.error?.song.id).toBe(2);
    device.finishSong();
    device.report();
    // Queue had 3 songs and we are already on song 3; starting a new queue clears the error.
    player.start(songs.slice(0, 3));
    expect(player.error).toBeNull();
  });

  test('all-failed queue exposes stopped error and clears on retry or playback', () => {
    const { device, player } = setup();
    const fail = () =>
      device.handlers.error?.({ loadId: device.loadId, index: device.trail.length - 1 });
    player.start(songs.slice(0, 2));
    fail();
    expect(player.error?.kind).toBe('skipped');
    fail();
    expect(player.playing).toBe(false);
    expect(player.error?.kind).toBe('stopped');
    expect(player.error?.song.id).toBe(2);
    expect(player.error?.message).toContain('Playback stopped');

    // Successful playback report clears a stopped-queue error.
    device.status = 'playing';
    device.report();
    expect(player.error).toBeNull();

    // Failing a single-track queue exposes a stopped error naming the song, and retry() clears it.
    player.start(songs.slice(0, 1));
    fail();
    expect(player.error?.kind).toBe('stopped');
    expect(player.error?.message).toContain('Song 1');
    player.retry();
    expect(player.error).toBeNull();
    expect(player.playing).toBe(true);
    expect(device.heard).toBe(1);
  });

  test('a song that fails while it waits stops the device, not the music', () => {
    const { device, player } = setup();
    player.start(songs.slice(0, 5));
    device.upcoming = device.upcoming.slice(0, 1); // song 3 failed: dropped, with all behind it
    device.finishSong();
    device.finishSong();
    device.report();
    expect([player.current?.id, device.heard, player.playing]).toEqual([3, 3, true]);
    device.handlers.error?.({ loadId: device.loadId, index: 0 });
    expect([device.heard, device.upcoming.length]).toEqual([4, 1]);
  });

  test('a new page takes over what plays, with what follows, less what is not on the phone', async () => {
    const { device, player } = setup();
    player.start(songs.slice(0, 5));
    device.finishSong();
    const trail = device.trail;

    const next = new OfflinePlayer(device, () => {});
    await next.adopt(songs.filter((each) => each.id !== 4));
    expect(next.current?.id).toBe(2);
    expect(device.trail).toBe(trail); // nothing was loaded again
    device.finishSong();
    device.finishSong();
    device.report();
    expect([next.current?.id, device.heard]).toEqual([5, 5]);
  });

  test('music that is not on the phone is not taken over', async () => {
    const { device, player } = setup();
    player.start(songs.slice(0, 2));
    const next = new OfflinePlayer(device, () => {});
    await next.adopt([song(9)]);
    expect(next.current).toBeNull();
  });

  test('a lock-screen press the device already carried out is not done twice', async () => {
    const { device, player } = setup();
    player.start(songs);
    device.handlers.remote?.({ id: 1, command: 'next' });
    await Promise.resolve().then(() => {});
    await Bun.sleep(0);
    expect(device.heard).toBe(2);
    device.expired = true;
    device.handlers.remote?.({ id: 2, command: 'next' });
    await Promise.resolve().then(() => {});
    await Bun.sleep(0);
    expect(device.heard).toBe(2);
  });

  test('adopts from full getState with upcoming intact and follows slim 1 Hz ticks without trail or upcoming', async () => {
    const { device, player } = setup();
    player.start(songs.slice(0, 6));
    device.finishSong();

    const adopted = new OfflinePlayer(device, () => {});
    await adopted.adopt(songs.slice(0, 6));
    expect(adopted.current?.id).toBe(2);
    expect(adopted.queue.map((each) => each.id)).toEqual([2, 3, 4, 5, 6]);

    // Slim 1 Hz tick omits both trail and upcoming.
    device.handlers.state?.({
      loadId: device.loadId,
      seq: device.seq,
      index: 1,
      status: 'playing',
      position: 45,
      duration: 200,
      ended: false
    });
    expect(adopted.current?.id).toBe(2);
    expect(adopted.playing).toBe(true);
    expect(adopted.position).toBe(45);

    // Slim tick after auto-advance (still without trail or upcoming) advances current track cleanly.
    device.finishSong();
    device.handlers.state?.({
      loadId: device.loadId,
      seq: device.seq,
      index: 2,
      status: 'playing',
      position: 5,
      duration: 200,
      ended: false
    });
    expect(adopted.current?.id).toBe(3);
    expect(adopted.position).toBe(5);
  });
});

test('only what is here is offered, in the order it was kept', () => {
  const library = {
    songs: [
      { ...song(1), state: 'ready' },
      { ...song(2), state: 'waiting' },
      { ...song(3), state: 'ready' }
    ],
    collections: [
      { id: 'a', title: 'A', subtitle: '', songIds: [3, 2, 1] },
      { id: 'b', title: 'B', subtitle: '', songIds: [2] }
    ]
  };
  expect(playable(library).map((c) => [c.id, c.songs.map((s) => s.id)])).toEqual([['a', [3, 1]]]);
  expect(playable(null)).toEqual([]);
});

test('shuffling keeps every song', () => {
  expect(shuffled([1, 2, 3, 4], () => 0).toSorted()).toEqual([1, 2, 3, 4]);
});

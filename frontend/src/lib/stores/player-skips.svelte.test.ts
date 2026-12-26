import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from 'vitest';
import type { SkipPress } from '#lib/skip-outbox.ts';
import type { PlaybackSyncHooks, PlayerRemote, PlayerSong, PlayOutcome } from './player.svelte';

let recorded: SkipPress[] = [];

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/api-client.ts', () => ({
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {})
}));
vi.mock('#lib/media-urls.ts', () => ({
  artistOfSong: vi.fn(() => ''),
  coverThumbUrl: () => null,
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));
vi.mock('#lib/skip-outbox.ts', () => ({
  tracksSkips: (song: PlayerSong) => song.streamUrl === `/api/mh/songs/${song.id}/stream`,
  skipAccount: () => 'me',
  recordSkip: (press: SkipPress) => recorded.push(press)
}));

class FakeAudio extends EventTarget {
  static instances: FakeAudio[] = [];
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = NaN;
  paused = true;
  loop = false;
  readyState = 0;
  error: { code: number } | null = null;
  play = vi.fn(async () => {
    this.paused = false;
  });
  pause = vi.fn(() => {
    this.paused = true;
  });
  load = vi.fn();
  removeAttribute = vi.fn();
  canPlayType = vi.fn(() => 'maybe');

  fail(code: number) {
    this.error = { code };
    this.dispatchEvent(new Event('error'));
  }

  playFrom(position: number) {
    this.readyState = 4;
    this.currentTime = position;
    this.dispatchEvent(new Event('playing'));
    this.dispatchEvent(new Event('timeupdate'));
  }

  loopToStart() {
    this.currentTime = 0;
    this.dispatchEvent(new Event('seeking'));
  }

  constructor() {
    super();
    FakeAudio.instances.push(this);
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});
const shareSong = (id: number): PlayerSong => ({
  ...song(id),
  streamUrl: `/api/mh/api/share/token/songs/${id}/stream`
});
const QUEUE = [song(1), song(2), song(3)];
const MEDIA_ERR_NETWORK = 2;

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

let doc: { hidden: boolean };
let handlers: Map<string, unknown>;
let fetchMock: Mock<(...args: unknown[]) => Promise<unknown>>;

async function loadPlayer() {
  const mod = await import('./player.svelte');
  mod.initPlayer();
  return { ...mod, audio: FakeAudio.instances.at(-1)! };
}

async function playing(queue = QUEUE) {
  const loaded = await loadPlayer();
  await loaded.playerStore.playSong(queue[0], queue);
  loaded.audio.playFrom(12.5);
  return loaded;
}

function fakeSync(overrides: Partial<PlayerRemote> = {}, outcome: PlayOutcome = 'played') {
  const remote = {
    active: true,
    heldByReachableDevice: true,
    song: song(9) as PlayerSong | null,
    isPlaying: true,
    currentTime: 42,
    duration: 180,
    hasNext: true,
    pause: vi.fn(),
    resume: vi.fn(),
    next: vi.fn(),
    previous: vi.fn(),
    seek: vi.fn(),
    ...overrides
  };
  return {
    remote,
    playIntent: vi.fn(),
    changed: vi.fn(),
    restoreGate: vi.fn(async () => true),
    playHere: vi.fn(() => Promise.resolve(outcome))
  } satisfies PlaybackSyncHooks;
}

const pressMediaKey = () => (handlers.get('nexttrack') as () => void)();

beforeEach(async () => {
  vi.resetModules();
  // A test that makes the radio refuse must not leave it refusing: a one-song queue would then have
  // no Next, and the media session would hold no handler for the key.
  const api = await import('#lib/api-client.ts');
  vi.mocked(api.fetchRadio).mockReset().mockResolvedValue([]);
  recorded = [];
  FakeAudio.instances = [];
  doc = { hidden: false };
  handlers = new Map();
  fetchMock = vi.fn<(...args: unknown[]) => Promise<unknown>>(async () => ({ ok: true }));
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', doc);
  vi.stubGlobal('MediaMetadata', class {});
  vi.stubGlobal('navigator', {
    mediaSession: {
      metadata: null,
      playbackState: 'none',
      setActionHandler: (action: string, handler: unknown) => handlers.set(action, handler),
      setPositionState: () => {}
    }
  });
  vi.stubGlobal('fetch', fetchMock);
  vi.stubGlobal('requestAnimationFrame', () => 0);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('a Next somebody pressed', () => {
  it('is recorded once, with the song it leaves and the second it had reached', async () => {
    const { playerStore } = await playing();

    playerStore.playNext();
    await settle();

    expect(recorded).toEqual([{ songId: 1, positionSeconds: 12.5, source: 'app' }]);
    expect(playerStore.currentSong?.id).toBe(2);
  });

  it('comes from the system when it is a media key, the lock screen or a headset', async () => {
    await playing();

    pressMediaKey();

    expect(recorded).toEqual([{ songId: 1, positionSeconds: 12.5, source: 'system' }]);
  });

  it('is counted at the end of the queue once the station supplies a song, and not before', async () => {
    vi.useFakeTimers();
    const api = await import('#lib/api-client.ts');
    const mediaUrls = await import('#lib/media-urls.ts');
    const { songsStore } = await import('#lib/stores/songs.svelte.ts');
    vi.mocked(mediaUrls.toPlayerSong).mockImplementation((row) => song((row as { id: number }).id));
    (songsStore.songsById as Map<number, unknown>).set(7, { id: 7 });
    const fetchRadio = vi.mocked(api.fetchRadio);
    fetchRadio.mockRejectedValue(new TypeError('Load failed'));
    const { playerStore, audio } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    await vi.advanceTimersByTimeAsync(0);
    audio.playFrom(30);
    expect(playerStore.hasNext).toBe(true);

    playerStore.playNext();
    await vi.advanceTimersByTimeAsync(0);
    expect(playerStore.currentSong?.id).toBe(1);
    expect(recorded).toEqual([]);

    fetchRadio.mockResolvedValue([7]);
    playerStore.playNext();
    await vi.advanceTimersByTimeAsync(0);
    expect(playerStore.currentSong?.id).toBe(7);
    expect(recorded).toEqual([{ songId: 1, positionSeconds: 30, source: 'app' }]);
  });

  it('is counted once when Next is pressed again while the station is asked', async () => {
    vi.useFakeTimers();
    const api = await import('#lib/api-client.ts');
    const mediaUrls = await import('#lib/media-urls.ts');
    const { songsStore } = await import('#lib/stores/songs.svelte.ts');
    vi.mocked(mediaUrls.toPlayerSong).mockImplementation((row) => song((row as { id: number }).id));
    const rows = songsStore.songsById as Map<number, unknown>;
    rows.set(7, { id: 7 });
    rows.set(8, { id: 8 });
    let answer: (ids: number[]) => void = () => {};
    vi.mocked(api.fetchRadio).mockImplementation(
      () => new Promise<number[]>((resolve) => (answer = resolve))
    );
    const { playerStore, audio } = await loadPlayer();
    await playerStore.playSong(song(1), [song(1)]);
    await vi.advanceTimersByTimeAsync(0);
    audio.playFrom(30);

    playerStore.playNext();
    playerStore.playNext();
    answer([7, 8]);
    await vi.advanceTimersByTimeAsync(0);

    expect(playerStore.currentSong?.id).toBe(7);
    expect(recorded).toEqual([{ songId: 1, positionSeconds: 30, source: 'app' }]);
  });
});

describe('what is not a skip', () => {
  it('moving on from a song that was just removed', async () => {
    const { playerStore } = await playing();

    playerStore.moveOnFromRemovedSong();
    await settle();

    expect(playerStore.currentSong?.id).toBe(2);
    expect(recorded).toEqual([]);
  });

  it('a song playing to its end', async () => {
    const { playerStore, audio } = await playing();
    audio.playFrom(200);
    doc.hidden = true;

    audio.loopToStart();

    expect(playerStore.currentSong?.id).toBe(2);
    expect(recorded).toEqual([]);
  });

  it('a track skipped because its stream would not play', async () => {
    vi.useFakeTimers();
    const { playerStore, audio } = await playing();
    doc.hidden = true;

    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(1000);
    audio.fail(MEDIA_ERR_NETWORK);
    vi.advanceTimersByTime(3000);
    audio.fail(MEDIA_ERR_NETWORK);

    expect(playerStore.currentSong?.id).toBe(2);
    expect(recorded).toEqual([]);
  });

  it('a Next this device carries out for another one', async () => {
    const { playerStore, localPlayback } = await playing();

    localPlayback.next();
    await settle();

    expect(playerStore.currentSong?.id).toBe(2);
    expect(recorded).toEqual([]);
  });

  it('a second press while the song the first one picked is still loading', async () => {
    const { playerStore } = await playing();
    fetchMock.mockImplementation(() => new Promise(() => {}));

    playerStore.playNext();
    playerStore.playNext();

    expect(recorded).toEqual([{ songId: 1, positionSeconds: 12.5, source: 'app' }]);
  });

  it('a press on a song that has played out and waits for the next one', async () => {
    const api = await import('#lib/api-client.ts');
    const mediaUrls = await import('#lib/media-urls.ts');
    const { songsStore } = await import('#lib/stores/songs.svelte.ts');
    vi.mocked(mediaUrls.toPlayerSong).mockImplementation((row) => song((row as { id: number }).id));
    (songsStore.songsById as Map<number, unknown>).set(7, { id: 7 });
    vi.mocked(api.fetchRadio).mockRejectedValue(new TypeError('Load failed'));
    const { playerStore, audio } = await playing([song(1)]);
    await settle();
    audio.playFrom(200);
    audio.loopToStart();
    await settle();

    vi.mocked(api.fetchRadio).mockResolvedValue([7]);
    playerStore.playNext();
    await settle();

    expect(playerStore.currentSong?.id).toBe(7);
    expect(recorded).toEqual([]);
  });

  it("a share link's track, which is in nobody's library", async () => {
    const { playerStore } = await playing([shareSong(1), shareSong(2)]);

    playerStore.playNext();
    await settle();

    expect(playerStore.currentSong?.id).toBe(2);
    expect(recorded).toEqual([]);
  });

  it('a press with nothing to move on to', async () => {
    const api = await import('#lib/api-client.ts');
    vi.mocked(api.fetchRadio).mockRejectedValue(Object.assign(new Error('No'), { status: 403 }));
    const { playerStore } = await playing([song(1)]);
    await settle();
    expect(playerStore.hasNext).toBe(false);

    playerStore.playNext();
    await settle();

    expect(recorded).toEqual([]);
  });
});

describe('while the session plays on another device', () => {
  it('records the press here, as this device saw the song, and steers that device', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    const sync = fakeSync();
    setPlaybackSync(sync);

    playerStore.playNext();

    expect(recorded).toEqual([{ songId: 9, positionSeconds: 42, source: 'app' }]);
    expect(sync.remote.next).toHaveBeenCalledTimes(1);
  });

  it('records a media key that picks the session up one song on', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    await playerStore.startQueue(QUEUE, 0);
    const sync = fakeSync();
    setPlaybackSync(sync);

    pressMediaKey();
    await settle();

    expect(recorded).toEqual([{ songId: 9, positionSeconds: 42, source: 'system' }]);
    expect(sync.playHere).toHaveBeenCalledWith('next');
  });

  it('records nothing when picking the session up stays on the same song', async () => {
    // A one-song queue has a Next only while its station may still add a song, so the station's
    // answer stays pending: an empty one would end it and take the media key's handler away.
    const api = await import('#lib/api-client.ts');
    vi.mocked(api.fetchRadio).mockReturnValue(new Promise(() => {}));
    const { playerStore, setPlaybackSync } = await loadPlayer();
    await playerStore.startQueue([song(9)], 0);
    setPlaybackSync(fakeSync());

    pressMediaKey();
    await settle();

    expect(recorded).toEqual([]);
  });

  it('records nothing when the session could not be picked up here', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    await playerStore.startQueue(QUEUE, 0);
    setPlaybackSync(fakeSync({}, 'failed'));

    pressMediaKey();
    await settle();

    expect(recorded).toEqual([]);
  });

  it('records nothing for a session that is only remembered: nobody was listening', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    const sync = fakeSync({ heldByReachableDevice: false, isPlaying: false });
    setPlaybackSync(sync);

    playerStore.playNext();

    expect(recorded).toEqual([]);
    expect(sync.remote.next).toHaveBeenCalledTimes(1);
  });

  it('records nothing when that device has no next song', async () => {
    const { playerStore, setPlaybackSync } = await loadPlayer();
    setPlaybackSync(fakeSync({ hasNext: false }));

    playerStore.playNext();

    expect(recorded).toEqual([]);
  });
});

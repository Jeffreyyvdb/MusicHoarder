import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong, PlaybackStreamHandlers } from '#lib/api-client.ts';
import type { PlaybackSession, PlaybackStateReport } from '#lib/playback-sync/wire.ts';
import { COMMAND_TIMEOUT_MS, HEARTBEAT_MS } from './playback-sync.svelte';

/**
 * Replays, against the real sync store, the counterexamples the explicit-state model check found
 * (`#lib/playback-sync/sync.invariants.test.ts`). The harness is the one
 * `playback-sync.svelte.test.ts` uses: the real player on a fake `<audio>`, a hand-driven stream,
 * the three playback calls stubbed. This tab is `ME`; the other device is `PHONE`.
 */

const toast = vi.hoisted(() =>
  Object.assign(vi.fn(), { error: vi.fn(), success: vi.fn(), info: vi.fn() })
);
const api = vi.hoisted(() => ({
  handlers: null as PlaybackStreamHandlers | null,
  opened: 0,
  reportPlaybackState: vi.fn(),
  sendPlaybackCommand: vi.fn(),
  fetchPlayback: vi.fn(),
  reportSongPlayed: vi.fn(async () => {})
}));
/** The library's rows; a test that needs them reactive swaps in a `SvelteMap`. */
const library = vi.hoisted(() => ({ rows: new Map<number, unknown>() }));

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast }));
vi.mock('#lib/hooks/viewport-insets.svelte.ts', () => ({ isInstalledApp: () => false }));
vi.mock('#lib/track-list-view.svelte', () => ({ artistOf: () => 'Artist' }));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    notePlayed: vi.fn(),
    get songsById() {
      return library.rows;
    }
  }
}));
vi.mock('#lib/api-client.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api-client.ts')>();
  return {
    ...actual,
    fetchRadio: vi.fn(async () => []),
    reportSongPlayed: api.reportSongPlayed,
    fetchPlayback: api.fetchPlayback,
    reportPlaybackState: api.reportPlaybackState,
    sendPlaybackCommand: api.sendPlaybackCommand,
    openPlaybackStream: (_device: unknown, handlers: PlaybackStreamHandlers) => {
      api.handlers = handlers;
      api.opened += 1;
      return () => {
        api.handlers = null;
      };
    }
  };
});

class FakeAudio {
  src = '';
  currentTime = 0;
  duration = 200;
  paused = true;
  volume = 1;
  playbackRate = 1;
  defaultPlaybackRate = 1;
  preservesPitch = true;
  preload = '';
  playResult: 'ok' | 'blocked' = 'ok';
  /** Set by a failed source; as on the real element, only a new load clears it (not `paused`). */
  error: { code: number } | null = null;
  readyState = 0;
  loop = false;
  /** `play()` stays unanswered (the stream buffering) until `finishLoading()`. */
  hold = false;
  private waiting: { resolve: () => void; reject: (err: unknown) => void } | null = null;
  private listeners = new Map<string, ((e: Event) => void)[]>();
  addEventListener(type: string, fn: (e: Event) => void) {
    this.listeners.set(type, [...(this.listeners.get(type) ?? []), fn]);
  }
  dispatch(type: string) {
    for (const fn of this.listeners.get(type) ?? []) fn(new Event(type));
  }
  setAttribute() {}
  removeAttribute() {}
  load() {
    this.currentTime = 0;
    this.paused = true;
    this.readyState = 0;
    this.error = null;
  }
  /**
   * The track plays out. The element loops (see the player's `songFinished`), so the end is audio
   * flowing near it and then the jump back to 0:00, never an `ended`.
   */
  end() {
    this.readyState = 4;
    this.currentTime = this.duration - 1;
    this.dispatch('playing');
    this.dispatch('timeupdate');
    this.currentTime = 0;
    this.dispatch('seeking');
  }
  play = vi.fn(() => {
    if (this.playResult === 'blocked') {
      return Promise.reject(new DOMException('no gesture', 'NotAllowedError'));
    }
    this.paused = false;
    this.dispatch('play');
    if (!this.hold) return Promise.resolve();
    return new Promise<void>((resolve, reject) => (this.waiting = { resolve, reject }));
  });
  finishLoading() {
    this.waiting?.resolve();
    this.waiting = null;
  }
  pause() {
    if (this.paused) return;
    this.paused = true;
    // As the real element does: a pause aborts a play() still waiting to start.
    this.waiting?.reject(new DOMException('interrupted by pause()', 'AbortError'));
    this.waiting = null;
    this.dispatch('pause');
  }
}

const ME = 'tab-mac-0001';
const PHONE = 'phone-00001';
const USER = { id: 'u1', email: 'a@example.com', role: 'Admin' as const, displayName: null };

let audio: FakeAudio | undefined;
let sessionStore: Map<string, string>;
/** Every session the "server" produces is newer than the last, as versions are. */
let version = 0;
const nextVersion = () => ++version;

beforeEach(() => {
  vi.resetModules();
  vi.useFakeTimers({
    toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date']
  });
  toast.mockClear();
  toast.error.mockClear();
  api.handlers = null;
  api.opened = 0;
  audio = undefined;
  api.reportPlaybackState.mockReset();
  // The server's answer to an accepted report: the session as this device just described it.
  api.reportPlaybackState.mockImplementation(async (report: PlaybackStateReport) => ({
    accepted: true,
    session: remoteSession({
      songId: report.songId,
      queue: report.queue ?? [report.songId],
      queueIndex: report.queue ? report.queueIndex : 0,
      positionMs: report.positionMs,
      isPlaying: report.isPlaying,
      radioSeedId: report.radioSeedId,
      activeDeviceId: report.deviceId,
      activeDeviceName: report.deviceName,
      lastCommandId: report.inResponseTo
    })
  }));
  api.sendPlaybackCommand.mockReset();
  api.fetchPlayback.mockReset();
  api.fetchPlayback.mockResolvedValue({ session: null, devices: [] });
  api.reportSongPlayed.mockClear();
  library.rows = new Map();
  for (const id of [1, 2, 3]) library.rows.set(id, row(id));

  sessionStore = new Map([['mh:device-id', ME]]);
  const storage = (map: Map<string, string>) => ({
    getItem: (k: string) => map.get(k) ?? null,
    setItem: (k: string, v: string) => void map.set(k, v),
    removeItem: (k: string) => void map.delete(k)
  });
  vi.stubGlobal(
    'Audio',
    class extends FakeAudio {
      constructor() {
        super();
        audio = this; // eslint-disable-line @typescript-eslint/no-this-alias
      }
    }
  );
  vi.stubGlobal('MediaMetadata', class {});
  vi.stubGlobal('BroadcastChannel', undefined);
  vi.stubGlobal('navigator', {
    userAgent:
      'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Safari/605.1.15',
    maxTouchPoints: 0,
    mediaSession: {
      metadata: null,
      playbackState: 'none',
      setActionHandler: () => {},
      setPositionState: () => {}
    }
  });
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => ({ ok: true }))
  );
  vi.stubGlobal('document', {
    hidden: false,
    visibilityState: 'visible',
    addEventListener: () => {}
  });
  vi.stubGlobal('window', {
    sessionStorage: storage(sessionStore),
    localStorage: storage(new Map([['mh:install-id', 'install-0001']])),
    addEventListener: () => {}
  });
  vi.stubGlobal('requestAnimationFrame', () => 0);
  vi.stubGlobal('cancelAnimationFrame', () => {});
});

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

function row(id: number): ApiSong {
  return {
    id,
    sourcePath: `/music/${id}.flac`,
    fileName: `${id}.flac`,
    fileSizeBytes: 1,
    title: `Song ${id}`,
    artist: 'Artist',
    durationSeconds: 200
  } as ApiSong;
}

const song = (id: number) => ({
  id,
  title: `Song ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`
});
const QUEUE = [song(1), song(2), song(3)];

function remoteSession(overrides: Partial<PlaybackSession> = {}): PlaybackSession {
  return {
    version: nextVersion(),
    songId: 2,
    title: 'Song 2',
    artist: 'Artist',
    album: null,
    queue: [1, 2, 3],
    queueIndex: 1,
    positionMs: 30_000,
    durationMs: 200_000,
    isPlaying: false,
    playbackRate: 1,
    radioSeedId: 7,
    shuffle: false,
    activeDeviceId: PHONE,
    activeDeviceName: 'Safari on iPhone',
    live: true,
    lastCommandId: null,
    updatedAtUtc: null,
    ...overrides
  };
}

const phoneDevice = {
  deviceId: PHONE,
  installId: 'install-phone',
  name: 'Safari on iPhone',
  kind: 'phone' as const,
  client: 'web' as const,
  online: true,
  isActive: true
};

/** Let promise chains and anything due within `ms` run. */
const flush = (ms = 0) => vi.advanceTimersByTimeAsync(ms);

async function boot(
  user: Parameters<typeof import('./playback-sync.svelte').playbackSync.start>[0] = USER
) {
  const player = await import('./player.svelte');
  const { playbackSync } = await import('./playback-sync.svelte');
  playbackSync.start(user);
  await flush(); // the tab's id settles, the stream opens
  return { ...player, playbackSync };
}

function reports(): PlaybackStateReport[] {
  return api.reportPlaybackState.mock.calls.map((call) => call[0] as PlaybackStateReport);
}

const deferred = () => {
  let resolve!: (value: unknown) => void;
  const promise = new Promise((r) => (resolve = r));
  return { promise, resolve };
};

describe('counterexample 1: one play intent claims twice', () => {
  async function run() {
    const { playerStore } = await boot();
    api.handlers!.onSnapshot({ session: null, devices: [phoneDevice] });
    const first = deferred();
    api.reportPlaybackState.mockImplementationOnce(() => first.promise);
    await playerStore.startQueue(QUEUE, 0);
    await flush(100);
    await flush(HEARTBEAT_MS);
    first.resolve({
      accepted: true,
      session: remoteSession({
        songId: 1,
        queueIndex: 0,
        isPlaying: true,
        activeDeviceId: ME,
        activeDeviceName: 'Safari on Mac'
      })
    });
    await flush();
    api.handlers!.onSession(remoteSession({ isPlaying: true }));
    await flush(100);
    return reports();
  }

  it.fails('sends one claim per play intent, so a later claim elsewhere stands', async () => {
    const sent = await run();
    expect(
      sent.filter((r) => r.claim),
      'claims sent for one play intent'
    ).toHaveLength(1);
    expect(audio!.paused, 'this tab steps aside for the phone that claimed after it').toBe(true);
  });

  it('pins the observed output: a second claim after the phone claimed, and this tab plays on', async () => {
    const sent = await run();
    expect(sent.map((r) => r.claim)).toEqual([true, true]);
    expect(audio!.paused).toBe(false);
  });
});

describe("counterexample 2: a reconnect's snapshot, older than the claim's answer, wins", () => {
  async function run() {
    const { playerStore } = await boot();
    const phonePlaying = remoteSession({ isPlaying: true });
    api.handlers!.onSnapshot({ session: phonePlaying, devices: [phoneDevice] });
    const staleOnReconnect = remoteSession({ isPlaying: true });
    await playerStore.startQueue(QUEUE, 0);
    await flush(100);
    expect(reports().at(-1)).toMatchObject({ claim: true });
    const answered = reports().length;
    api.handlers!.onSnapshot({ session: staleOnReconnect, devices: [phoneDevice] });
    const ours = remoteSession({
      songId: 1,
      queueIndex: 0,
      isPlaying: false,
      activeDeviceId: ME,
      activeDeviceName: 'Safari on Mac'
    });
    api.handlers!.onSession(ours);
    await flush(1000);
    return { answered, playerStore };
  }

  it.fails('keeps playing on the device a person last pressed Play on', async () => {
    await run();
    expect(audio!.paused, 'the device that claimed last is silent').toBe(false);
  });

  it('pins the observed output: this tab paused and said so, though the session names it again', async () => {
    const { answered } = await run();
    const { playbackSync } = await import('./playback-sync.svelte');
    expect(audio!.paused).toBe(true);
    expect(toast).toHaveBeenCalledWith('Now playing on Safari on iPhone', expect.anything());
    expect(playbackSync.mode).toBe('local');
    expect(reports().slice(answered)).toEqual([]);
  });
});

describe('counterexample 3: that stale snapshot lands a transfer the target never received', () => {
  async function run() {
    const { playerStore, playbackSync } = await boot();
    api.handlers!.onSnapshot({
      session: remoteSession({ isPlaying: true }),
      devices: [phoneDevice]
    });
    const staleOnReconnect = remoteSession({ isPlaying: true });
    await playerStore.startQueue(QUEUE, 0);
    await flush(100);
    api.sendPlaybackCommand.mockResolvedValue('cmd-1');
    playbackSync.transferTo(PHONE);
    await flush();
    api.handlers!.onSnapshot({ session: staleOnReconnect, devices: [phoneDevice] });
    await flush(COMMAND_TIMEOUT_MS + 1000);
  }

  it.fails('says "Couldn\'t reach" when the phone never took the session', async () => {
    await run();
    expect(toast.error).toHaveBeenCalledWith('Couldn’t reach Safari on iPhone', undefined);
  });

  it('pins the observed output: silence here, and no word that the phone never got it', async () => {
    await run();
    expect(toast.error).not.toHaveBeenCalled();
    expect(audio!.paused).toBe(true);
  });
});

describe('counterexample 4: a command sent before a Play here is carried out after it', () => {
  /**
   * The phone sent Pause (or Next) to this tab, which held the session; before it arrived, the
   * person picked a song here. Nothing ties a command to the session it was sent against, so the
   * stale command acts on the new pick.
   */
  async function run(command: 'pause' | 'next', pick: number) {
    const { playerStore } = await boot();
    api.handlers!.onSnapshot({ session: null, devices: [phoneDevice] });
    await playerStore.startQueue(QUEUE, 1);
    await flush(100);
    await playerStore.startQueue(QUEUE, pick);
    api.handlers!.onCommand({
      commandId: 'c-before',
      command,
      positionMs: null,
      fromDeviceId: PHONE,
      fromDeviceName: 'Safari on iPhone'
    });
    await flush(100);
    return playerStore;
  }

  it.fails('plays the song the person picked last', async () => {
    const pause = await run('pause', 0);
    expect(audio!.paused, 'the pick is not paused by an older Pause').toBe(false);
    expect(pause.currentSong?.id).toBe(1);
  });

  it('pins the observed output: the older Pause stops the new pick', async () => {
    const player = await run('pause', 0);
    expect(audio!.paused).toBe(true);
    expect(player.currentSong?.id).toBe(1);
  });

  it('pins the observed output: an older Next skips the new pick', async () => {
    const player = await run('next', 0);
    expect(player.currentSong?.id).toBe(2);
  });
});

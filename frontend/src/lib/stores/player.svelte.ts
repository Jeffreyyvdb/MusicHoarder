import { untrack } from 'svelte';
import { browser } from '$app/env';
import { toast } from 'svelte-sonner';
import type { ApiSong } from '#lib/api-client.ts';
import { artistOfSong, coverThumbUrl, toPlayerSong } from '#lib/media-urls.ts';
import { isCatalogSong } from '#lib/catalog-song.ts';
import { isRefusal } from '#lib/refusal.ts';
import {
  convertedStreamUrl,
  createUnplayableFormats,
  isTranscodedStreamUrl,
  needsConversion,
  preferredTranscodeFormat,
  transcodedStreamUrl,
  type UnplayableFormats
} from '#lib/audio-formats.ts';
import { nativePlatform } from '#lib/native/shell.ts';
import { googleCast, type CastReceiverInfo } from '#lib/cast/google-cast.svelte.ts';
import { playbackQualityStore } from '#lib/stores/playback-quality.svelte.ts';
import {
  createNativeAudio,
  transitionsAvailable,
  type NativeAudio,
  type NativeSleepTimer,
  type NativeTrack,
  type PlayerAudio,
  type RemoteCommand
} from '#lib/native/native-audio.ts';
import {
  canAutoResume,
  createPlaybackSnapshotStore,
  type PlaybackSnapshot,
  type PlaybackSnapshotStore,
  type PlaybackSource
} from '#lib/player-snapshot.ts';
import { describeDevice } from '#lib/playback-sync/device.ts';
import { QUEUE_CAP, QUEUE_KEEP_BEHIND } from '#lib/playback-sync/session.ts';
import { computeTrackGain } from '#lib/audio/replay-gain.ts';
import { equalPowerGains, resolveCrossfadeSeconds } from '#lib/audio/transitions.ts';
import {
  clampBandGainDb,
  computeEqualizerHeadroomLinear,
  EQUALIZER_BANDS,
  EQUALIZER_PEAKING_Q
} from '#lib/audio/equalizer.ts';
import { playbackSettingsStore } from '#lib/stores/playback-settings.svelte.ts';
import { previousAction } from '#lib/player-seek.ts';
import { shuffleUpcoming, startShuffled, unshuffle } from '#lib/player-shuffle.ts';
import type { ShuffleScope } from '#lib/shuffle-prefs.ts';
import { offlineStore } from '#lib/stores/offline.svelte.ts';
import { shufflePrefs } from '#lib/stores/shuffle-prefs.svelte.ts';
import {
  NO_QUEUED,
  carryQueued,
  clearQueued,
  enqueue,
  moveUpcoming,
  queuedCount,
  queuedRange,
  queuedSongs,
  removeUpcoming,
  restoreUpcoming,
  type QueueEdit,
  type QueuedBlock
} from '#lib/player-queue.ts';
import {
  recordSkip,
  skipAccount,
  tracksSkips,
  type SkipPress,
  type SkipSource
} from '#lib/skip-outbox.ts';
import type { PlaybackStatus } from '#lib/playback-status.ts';
import {
  appliesTo,
  browserClock,
  createWakeGuard,
  watchForWake,
  type WakeGuard
} from '#lib/wake-guard.ts';
import { ScrobbleTracker } from '#lib/stores/scrobble-tracker.ts';

export type { PlaybackStatus };

const scrobbleTracker = new ScrobbleTracker();

type PlayerApiClient = Pick<
  typeof import('#lib/api-client.ts'),
  | 'ApiError'
  | 'fetchRadio'
  | 'reportScrobbleNowPlaying'
  | 'reportSongPlayed'
  | 'resolveCatalogFullSong'
  | 'submitScrobble'
  | 'warmCatalogSong'
>;
type PlayerSongsStore = (typeof import('#lib/stores/songs.svelte.ts'))['songsStore'];

let cachedPlayerApi: PlayerApiClient | null = null;
let playerApiPromise: Promise<PlayerApiClient> | null = null;
let cachedSongsStore: PlayerSongsStore | null = null;
let songsStorePromise: Promise<PlayerSongsStore> | null = null;

function loadPlayerApi(): Promise<PlayerApiClient> {
  if (cachedPlayerApi) return Promise.resolve(cachedPlayerApi);
  playerApiPromise ??= import('#lib/api-client.ts').then((mod) => {
    cachedPlayerApi = mod;
    return mod;
  });
  return playerApiPromise;
}

function loadSongsStore(): Promise<PlayerSongsStore> {
  if (cachedSongsStore) return Promise.resolve(cachedSongsStore);
  songsStorePromise ??= import('#lib/stores/songs.svelte.ts').then((mod) => {
    cachedSongsStore = mod.songsStore;
    return mod.songsStore;
  });
  return songsStorePromise;
}

/** Preload the authenticated library/API helpers used by signed-in playback paths. */
export async function preloadPlayerLibraryDeps(): Promise<void> {
  await Promise.all([loadPlayerApi(), loadSongsStore()]);
}

/** How the loaded song replaced the one before: a step forward or back through the queue, or any other change. */
export type TrackStep = 'next' | 'previous' | 'swap';

export type RepeatMode = 'off' | 'all' | 'one';

export interface PlayerSong {
  id: number;
  title: string;
  artist: string;
  streamUrl: string;
  /** Album-art URL (or null to fall back to the tinted Cover placeholder). */
  coverUrl?: string | null;
  /** Album name, surfaced on the OS Media Session tile (or null/omitted). */
  album?: string | null;
  /**
   * The file's format ('opus', see `formatOf`), when known. Decides whether this browser gets the
   * file as it is or the server's decoded stream of it; unknown means the original is tried first.
   */
  format?: string | null;
  /**
   * A bare id kept from the account's session, picked up before the library's rows arrived; it
   * becomes its row once they do (see `hydrateStandIns`).
   */
  standIn?: boolean;
  /**
   * The Deezer id of a track that streams from the catalog instead of the library, set on those
   * entries only (see `catalogPlayerSong`, and `isCatalogSong` for what it switches off).
   */
  catalogId?: string;
  /** ReplayGain 2.0 / Opus R128 track loudness adjustment in dB (-18 LUFS reference). */
  replayGainTrackGain?: number | null;
  /** ReplayGain track sample peak (linear amplitude). */
  replayGainTrackPeak?: number | null;
  /** ReplayGain 2.0 / Opus R128 album loudness adjustment in dB (-18 LUFS reference). */
  replayGainAlbumGain?: number | null;
  /** ReplayGain album sample peak (linear amplitude). */
  replayGainAlbumPeak?: number | null;
}

let currentSong = $state<PlayerSong | null>(null);
/** Compared by identity with `currentSong`, which holds the state proxy of the song assigned to it: record it after the assignment. */
let arrival: { song: PlayerSong; step: 'next' | 'previous' } | null = null;
let isPlaying = $state(false);
let bufferingVisible = $state(false);
let reconnecting = $state(false);
let playbackFailed = $state(false);
let currentTime = $state(0);
let duration = $state(0);
let volumeState = $state(1);
const localPlayListeners = new Set<() => void>();
const volumeListeners = new Set<(volume: number) => void>();

function notifyLocalPlay() {
  for (const listener of localPlayListeners) {
    try {
      listener();
    } catch {
      // A failing listener must not disrupt playback.
    }
  }
}

function notifyVolumeChange(volume: number) {
  for (const listener of volumeListeners) {
    try {
      listener(volume);
    } catch {
      // A failing listener must not disrupt volume updates.
    }
  }
}
/**
 * Playback speed (1 = normal). Pitch is preserved (`preservesPitch`), so
 * slowing a song down keeps it singable — this exists for practising along
 * with tracks, not chipmunk mode. Session-scoped and sticky across tracks;
 * a reload returns to 1× so nobody is left wondering why everything drags.
 */
let playbackRateState = $state(1);
/**
 * Ordered playback context the current song was started from (an album's
 * tracks, a review list, etc.). `queueIndex` points at `currentSong` within it.
 * When a song ends we advance to `queue[queueIndex + 1]`; reaching the end no
 * longer stops playback — the radio appends more (see `topUpRadio`).
 *
 * `$state.raw` on purpose: the queue can be the whole library, it is only ever replaced (never
 * edited in place), and a deep proxy over thousands of rows made every read and every snapshot
 * of it cost main-thread time between a tap and the sound.
 */
let queue = $state.raw<PlayerSong[]>([]);
let queueSource = $state.raw<PlaybackSource | null>(null);
let queueIndex = $state(-1);
/**
 * Shuffle, as a mode of the current queue: what follows the playing song is in random order. A
 * list with a shuffle scope (an album, a playlist, Tracks) starts in the state that scope
 * remembers, and the state its queue is left in is what the scope remembers next (`seedQueue`,
 * `toggleShuffle`), so Now Playing's button and the list's own always agree. A list without one
 * (an agent's "play these in order", a shelf) plays in its own order unless asked to shuffle.
 */
let shuffleOn = $state(false);
/**
 * Repeat mode for the current local queue: `'off'` advances sequentially and hands off to radio at
 * the tail, `'all'` wraps back to index 0, and `'one'` loops the current track in place.
 */
let repeatMode = $state<RepeatMode>('off');
export type SleepTimerMode = 'off' | 'duration' | 'end_of_track';
/**
 * Local sleep timer state: `'off'`, `'duration'` (pauses when `sleepTimerEndsAt` elapses), or
 * `'end_of_track'` (pauses once the current track finishes, even when repeat-one is active).
 */
let sleepTimerMode = $state<SleepTimerMode>('off');
let sleepTimerEndsAt = $state<number | null>(null);
let sleepTimerRemainingSeconds = $state(0);
let sleepTimerTimeout: ReturnType<typeof setTimeout> | null = null;
let sleepTimerInterval: ReturnType<typeof setInterval> | null = null;
/**
 * The list the shuffled queue was made from, in its own order: what turning shuffle off goes back
 * to. Null when that order is not known here (a reload, a session picked up from another device);
 * turning shuffle off then keeps the queue as it is.
 */
let unshuffledQueue: PlayerSong[] | null = null;
/**
 * "Next in queue": the run of `queue` holding the songs someone added by hand (a row's swipe, Add
 * to queue, Play next). They play after the current song and before the rest of the list, survive
 * Shuffle, and carry over to the next list started. See `#lib/player-queue`.
 */
let queuedBlock = $state<QueuedBlock>(NO_QUEUED);
/**
 * The entries `addToQueue` put in the queue: each add inserts a copy of its song, so an added entry
 * is told apart from the list's own entry of the same song once it has played and left the run.
 * Turning Shuffle off reads it to find where in the list the music had got to.
 */
const addedByHand = new WeakSet<PlayerSong>();

/**
 * The track this station was built from: the last song the user *chose*, not
 * whatever the radio happens to be playing now. Anchoring it keeps a station
 * coherent — reseeding from each appended track lets it wander off in a few
 * hops until it has nothing to do with what was picked.
 */
let radioSeedId = $state<number | null>(null);
/** True once the server has no unplayed neighbour left; stops us asking again. */
let radioExhausted = $state(false);
/** The in-flight top-up, so a prefetch and an `ended` cannot both ask. */
let radioTopUp: Promise<boolean> | null = null;

/** Tracks fetched per top-up. Enough to outlive a few skips without a stall. */
const RADIO_BATCH = 20;
/** Remaining tracks at which the next batch is fetched, so the gap is inaudible. */
const RADIO_PREFETCH_AT = 2;
/** Ids sent as already-heard. Matches the server's own cap on the parameter. */
const RADIO_EXCLUDE_CAP = 400;
/**
 * Set to true while the in-page TrackPanel is mounted with its own waveform
 * player. The global MiniPlayer hides itself when this is true to avoid
 * stacking two bottom-anchored controls.
 */
let panelMountedCount = $state(0);
/**
 * True after the user hides the MiniPlayer ("Hide player" in its menu, in Now Playing's ⋯ menu,
 * or the md+ bar's close). Hiding leaves playback running and keeps `currentSong`/`queue`
 * intact — the lock screen / Control Center controls keep working, and pressing play anywhere
 * (row, panel, OS media keys) clears the flag so the bar comes back with its full state. Only
 * `stop()` tears state down.
 */
let miniPlayerDismissed = $state(false);
/**
 * Whether an AirPlay receiver is in reach. Only Safari reports it (the
 * `webkitplaybacktargetavailabilitychanged` event on the media element), so everywhere else this
 * stays false and Now Playing shows no route button — a button that opens nothing is worse than
 * none.
 */
let airPlayAvailable = $state(false);

// ── The account's playback session ("Connect") ─────────────────────────────
// One session per account, held by one device at a time (see $lib/stores/playback-sync). The app
// layout plugs it in with `setPlaybackSync`; the anonymous share page and the demo account never
// do, and without it every function below behaves exactly as it always has. With it:
//  • a local play intent (a pick, Play, resume, Next/Previous, a media key) calls `playIntent()`,
//    which makes this device the one holding the session;
//  • any change to local playback calls `changed()`, reported while this device holds it;
//  • while the session is held elsewhere (or only remembered), the store's getters show IT
//    instead of the local element's leftovers, and the transport steers it — so every component
//    reading `playerStore` follows without knowing the feature exists.

/** The session as the player shows it while it lives on another device, or is only remembered. */
export interface PlayerRemote {
  /** True in remote/remembered mode: the getters and the transport route here. */
  readonly active: boolean;
  readonly heldByReachableDevice: boolean;
  readonly song: PlayerSong | null;
  readonly isPlaying: boolean;
  /** Seconds, extrapolated from the last report. */
  readonly currentTime: number;
  readonly duration: number;
  readonly hasNext: boolean;
  pause(): void;
  /** Resumes the other device; for a remembered session, picks it up here. */
  resume(): void;
  next(): void;
  previous(): void;
  seek(seconds: number): void;
}

export interface PlaybackSyncHooks {
  readonly remote: PlayerRemote;
  /** A local play intent happened on this device. */
  playIntent(): void;
  /** Local playback changed: play/pause, a seek, a new track or queue, the rate. */
  changed(): void;
  /** After a reload: resolves true when the restored queue may start playing on its own. */
  restoreGate(): Promise<boolean>;
  /** A media key while the session is shown from elsewhere: pick it up here (one on, one back). */
  playHere(step: 'none' | 'next' | 'previous'): Promise<PlayOutcome>;
}

let sync = $state.raw<PlaybackSyncHooks | null>(null);

/** Plug the account's session in (the app layout), or take it out again (null). */
export function setPlaybackSync(hooks: PlaybackSyncHooks | null): void {
  sync = hooks;
  if (hooks) {
    void loadPlayerApi();
    void loadSongsStore();
  }
}

/** The session being shown instead of the local element, or null in local mode. */
function remoteView(): PlayerRemote | null {
  const hooks = sync;
  return hooks && hooks.remote.active ? hooks.remote : null;
}

let audioEl: PlayerAudio | null = null;
/**
 * The same object as `audioEl` inside the native app shell, where the device's own player stands
 * in for the audio element (see `#lib/native/native-audio`); null in a browser.
 */
let nativeEl: NativeAudio | null = null;
/** Whether the loaded source is the server's decoded stream rather than the file as it is. */
let sourceIsConverted = false;
/**
 * Whether the listener wants sound: set by every play intent, cleared by pause. A fallback to the
 * decoded stream keeps it, so a paused song stays paused and a playing one carries on.
 */
let wantsPlayback = false;
/** A format that looks unplayable here, until its decoded stream loads (see `fallBackToConverted`). */
let suspectedFormat: {
  songId: number;
  format: string;
  originalReachable: Promise<boolean>;
} | null = null;
let unplayable: UnplayableFormats | null = null;
/**
 * The second the loaded stream last played at, off `timeupdate`: where a reload resumes, and what
 * tells the loop coming round from a seek (see `cameRoundToStart`). The reactive `currentTime`
 * cannot serve, because it is written by the rAF loop, which does not run while the page is hidden.
 */
let lastPlayedPosition = 0;
/**
 * Whether the loaded source has produced audio — what makes a later `waiting` a stall, and a jump
 * back to its start the loop coming round.
 */
let sourceHasPlayed = false;
/**
 * Retries spent on the loaded track — reloads of its stream, or, once it has ended, asks of the
 * station for what follows — and the second the last reload resumed from.
 */
let trackRetries = 0;
let retriedFrom = 0;
/** Tracks skipped for failing since audio last played. */
let skipsInARow = 0;
/** Set once the player gave up on a stream, so the next Play reloads it instead of poking it. */
let sourceNeedsReload = false;
/**
 * The loaded song played to its end (see `songFinished`) and the next one has not replaced it yet.
 * The element loops, so `ended` never says so.
 */
let sourceFinished = false;
let recoveryTimer: ReturnType<typeof setTimeout> | null = null;
let stallTimer: ReturnType<typeof setTimeout> | null = null;
let bufferingTimer: ReturnType<typeof setTimeout> | null = null;
/** Pre-mute level, restored on unmute so toggling mute is non-destructive. */
let lastNonZeroVolume = 1;
let loadGeneration = 0;
/** Ends the catalog lookup the current load waits for. */
let catalogLookup: AbortController | null = null;
/**
 * The pick whose pre-flight is on its way (see `loadAndPlay`): the queue has moved to it, the
 * element has not yet. Stale once another load bumps the generation.
 */
let pendingLoad = $state.raw<{ gen: number; songId: number } | null>(null);
/**
 * The generation of a song put on the element without playing it (see `dropPendingLoad`): its
 * listen is counted when it first plays, not when it loaded. Stale once another load bumps it.
 */
let listenOwed: number | null = null;
let rafHandle: number | null = null;
/** The wait between one position commit and the frame that makes the next (see `startRaf`). */
let tickTimer: ReturnType<typeof setTimeout> | null = null;

/**
 * How often `currentTime` is committed while playing: about 10 Hz. Every commit is a render (the
 * scrubber, the mini player's progress, the synced lyric line), so this is also how many frames a
 * second a playing song asks of the main thread. Nothing needs the position finer than that from
 * here: the Media Session, a seek and a report to the session read it off the element.
 */
const TIME_WRITE_INTERVAL_MS = 100;
/**
 * How much of that interval is spent in a timer. The frame asked for when it fires supplies the
 * rest (up to 16 ms on a 60 Hz screen), which lands the next commit on the interval.
 */
const TICK_WAIT_MS = TIME_WRITE_INTERVAL_MS - 10;

/**
 * How often the playing position is written to the reload snapshot. The unload hook writes
 * the exact second a reload happens at; this is the safety net for a tab that dies without
 * one (a crash, a killed process), where losing a few seconds is fine and losing the queue
 * is not.
 */
const POSITION_PERSIST_INTERVAL_MS = 5000;

/**
 * The position loop: commit `currentTime`, wait out most of the interval in a timer, then take
 * one animation frame for the next commit. It used to ask for a frame on every frame and commit
 * on one in six, and a frame that is asked for is a frame the browser runs its whole rendering
 * pipeline for: 60 times a second for as long as a song played, most of them to draw nothing new.
 * The frame stays at the end of the chain so a commit lands where a frame starts, and so the loop
 * still parks while the page is hidden (frames do not fire there), exactly as it did.
 */
function startRaf() {
  if (rafHandle !== null || tickTimer !== null) return;
  // Counted from the first frame of this run, so a track that has just started does not write at
  // once: whatever started it has already asked for a write, a moment from now (`schedulePersist`).
  let positionPersistedAt: number | null = null;
  const tick = (now: number) => {
    rafHandle = null;
    if (audioEl) currentTime = audioEl.currentTime;
    if (positionPersistedAt === null) {
      positionPersistedAt = now;
    } else if (now - positionPersistedAt >= POSITION_PERSIST_INTERVAL_MS) {
      positionPersistedAt = now;
      persistPlayback();
    }
    tickTimer = setTimeout(() => {
      tickTimer = null;
      rafHandle = requestAnimationFrame(tick);
    }, TICK_WAIT_MS);
  };
  rafHandle = requestAnimationFrame(tick);
}

function stopRaf() {
  if (tickTimer !== null) {
    clearTimeout(tickTimer);
    tickTimer = null;
  }
  if (rafHandle !== null) {
    cancelAnimationFrame(rafHandle);
    rafHandle = null;
  }
}

// ── OS Media Session integration ───────────────────────────────────────────
// Feed `navigator.mediaSession` so the OS "Now Playing" surfaces (macOS Control
// Center, lock screens, Bluetooth/car displays, hardware media keys) show the
// current song and drive the in-app queue. All entry points are feature-detected
// so SSR and browsers without support (or partial support) are silent no-ops —
// each `setActionHandler` is also try/caught since older WebKit throws on
// actions it doesn't recognise.

function mediaSession(): MediaSession | null {
  if (!browser || !('mediaSession' in navigator)) return null;
  return navigator.mediaSession;
}

function updateMediaMetadata(song: PlayerSong) {
  const track = nativeTrack(song, queueIndex);
  nativeEl?.setMetadata(track);
  const ms = mediaSession();
  if (!ms) return;
  // Omit `artwork` entirely when there's no cover.
  ms.metadata = new MediaMetadata({
    title: track.title,
    artist: track.artist,
    album: track.album,
    artwork: track.artwork ? [{ src: track.artwork, sizes: '512x512', type: 'image/webp' }] : []
  });
}

/**
 * Tell the OS where the song is. The second comes off the element, not from the reactive
 * `currentTime`: that one is committed by the position loop, which parks while the page is hidden,
 * and the lock screen is exactly where this is read. A stream reloaded in the background would
 * otherwise be reported at the second the app left the screen, and the OS counts on from there.
 */
function updatePositionState() {
  const ms = mediaSession();
  if (!ms?.setPositionState) return;
  if (!Number.isFinite(duration) || duration <= 0) return;
  const position = audioEl?.currentTime ?? currentTime;
  ms.setPositionState({
    duration,
    position: Math.min(Math.max(0, position), duration),
    playbackRate: playbackRateState
  });
}

/** (Re)register action handlers, nulling prev/next at the queue ends so the OS greys them out. */
function refreshActionHandlers() {
  syncNativeQueue();
  const ms = mediaSession();
  if (!ms) return;
  const set = (action: MediaSessionAction, handler: MediaSessionActionHandler | null) => {
    try {
      ms.setActionHandler(action, handler);
    } catch {
      // Action unsupported by this browser — ignore.
    }
  };
  // The OS controls are this device's own: a media key, the lock screen or a headset press is a
  // local play intent even while the session plays elsewhere — there it picks the session up here
  // (continuing what the account was listening to) rather than steering the other device.
  set('play', osPlay);
  set('pause', () => remoteCommand('pause'));
  set('previoustrack', remoteAvailable('previous') ? () => remoteCommand('previous') : null);
  set('nexttrack', remoteAvailable('next') ? () => remoteCommand('next') : null);
  set('seekto', (details) => remoteCommand('seek', details.seekTime));
  // No `seekbackward` / `seekforward`: iOS shows either the track pair or the seek pair, never
  // both, and picks the seek pair whenever it is registered, which puts ±10s buttons where
  // previous/next belong on the lock screen, Control Center and Dynamic Island.
}

// ── The native app shell ───────────────────────────────────────────────────
// There the device's player holds the loaded track and the ones that follow it, so a song's end
// needs nothing from the page (see `#lib/native/native-audio`). The store's part is to keep the
// device told what follows, and to take the lock screen's commands from it: the page's own Media
// Session describes an audio element, and in the shell there is none.

/** How many tracks ahead the device is given: what plays on while the page sleeps. */
const NATIVE_UPCOMING = 20;

function trackGainFor(song: PlayerSong, index: number): number {
  const previousAlbum = index > 0 ? (queue[index - 1]?.album ?? null) : null;
  const nextAlbum =
    index >= 0 && index + 1 < queue.length ? (queue[index + 1]?.album ?? null) : null;
  return computeTrackGain(
    song,
    { shuffleOn, previousAlbum, nextAlbum },
    playbackSettingsStore.current
  );
}

function nativeTrack(song: PlayerSong, index = queueIndex): NativeTrack {
  return {
    url: streamSourceFor(song).url,
    title: song.title,
    artist: song.artist,
    album: song.album ?? '',
    // Our own cover endpoint is sized to the 512px WebP bucket; external URLs (Spotify CDN) pass
    // through unchanged.
    artwork: coverThumbUrl(song.coverUrl, 512) ?? null,
    ...(tracksSkips(song) ? { songId: song.id, accountId: skipAccount() ?? undefined } : {}),
    gain: trackGainFor(song, index)
  };
}

/** Tell the device what follows the loaded track, and which of Next and Previous can work. */
function syncNativeQueue() {
  const native = nativeEl;
  if (!native) return;
  untrack(() => {
    native.setCommands(remoteAvailable('next'), remoteAvailable('previous'));
    native.setRepeatMode(repeatMode);
    native.setSleepTimer(nativeSleepTimerPayload());
    native.setTransitions({
      crossfadeSeconds: playbackSettingsStore.crossfadeSeconds,
      preserveAlbumGapless: playbackSettingsStore.preserveAlbumGapless && !shuffleOn
    });
    const upcoming: NativeTrack[] = [];
    if (queueIndex >= 0 && queue.length > 0) {
      if (repeatMode === 'all') {
        for (let offset = 1; offset <= NATIVE_UPCOMING; offset++) {
          const idx = (queueIndex + offset) % queue.length;
          upcoming.push(nativeTrack(queue[idx], idx));
        }
      } else {
        const end = Math.min(queue.length, queueIndex + 1 + NATIVE_UPCOMING);
        for (let idx = queueIndex + 1; idx < end; idx++) {
          upcoming.push(nativeTrack(queue[idx], idx));
        }
      }
    }
    native.setUpcoming(upcoming);
  });
}

/**
 * Whether Next or Previous can do anything, which is when the OS offers it. Previous is live
 * whenever a track is loaded: at the head of the queue it restarts the track (see playPrevious),
 * so greying it out there would hide a working control.
 */
function remoteAvailable(step: 'next' | 'previous'): boolean {
  return step === 'next' ? canAdvance() : queueIndex >= 0;
}

/**
 * Set while the page's Media Session takes this computer's OS controls (never in the app shell or
 * on a phone; see `#lib/wake-guard`).
 */
let wakeGuard: WakeGuard | null = null;

function startWakeGuard() {
  if (wakeGuard || nativeEl) return;
  const { kind } = describeDevice(navigator.userAgent ?? '', {
    maxTouchPoints: navigator.maxTouchPoints ?? 0
  });
  if (!appliesTo(kind)) return;
  wakeGuard = createWakeGuard(browserClock);
  watchForWake(wakeGuard); // for the page's lifetime, like the element it guards
}

/**
 * The OS asked the page to play. Just after the computer wakes that is the system's own doing
 * (macOS sends the Now Playing app a play as it comes back) — paused music would start the moment
 * the lid opens. Left paused instead; a press a few seconds later plays as usual.
 */
function osPlay() {
  if (wakeGuard?.justWoke()) {
    if (!isPlaying) setPlaybackState('paused'); // the OS may already show it playing
    return;
  }
  remoteCommand('play');
}

/**
 * A press on the lock screen, Control Center, a media key or a headset: one table for the page's
 * Media Session and the native shell's remote commands.
 */
function remoteCommand(command: RemoteCommand, time?: number | null, origin?: 'widget') {
  if (command === 'pause' || (command === 'toggle' && isPlaying)) pauseHere();
  else if (command === 'play' || command === 'toggle') mediaKey('none');
  else if (command === 'next' || command === 'previous') {
    if (remoteAvailable(command)) mediaKey(command, origin ?? 'system');
  } else if (typeof time === 'number') mediaSeek(time);
}

function mediaKey(step: 'none' | 'next' | 'previous', source: SkipSource = 'system') {
  if (sync && remoteView()) {
    const skip = step === 'next' ? skipToRecord(source) : null;
    void sync.playHere(step).then((outcome) => {
      // Picking the session up here at its last song stays on that song: nothing was skipped.
      if (skip && outcome !== 'failed' && currentSong?.id !== skip.songId) recordSkip(skip);
    });
    return;
  }
  if (step === 'next') playNext(source);
  else if (step === 'previous') playPrevious();
  else localResume();
}

/** A scrub on the lock screen moves this device's own track; the leftovers of a session that
 *  moved on are not worth seeking. */
function mediaSeek(time: number) {
  if (!remoteView()) localSeek(time);
}

function setPlaybackState(state: MediaSessionPlaybackState) {
  const ms = mediaSession();
  if (ms) ms.playbackState = state;
}

// ── Background playback ────────────────────────────────────────────────────
// An installed iOS Home Screen app keeps playing after it leaves the foreground
// only while its audio session is in the long-form `playback` category, the one
// Spotify uses. Under the Audio Session API's default `auto` type WebKit infers
// that category from whatever is audible at each moment, and after ~2s with
// nothing audible (between two tracks, a stream still buffering) it lets the
// category lapse. Declaring `playback` pins it. Claimed on each play intent
// rather than at boot, so opening the app claims nothing; feature-detected, so
// browsers without `navigator.audioSession` skip it.

type AudioSessionNavigator = Navigator & { audioSession?: { type: string } };

function claimPlaybackAudioSession() {
  // The native shell's player holds the device's audio session itself.
  if (!browser || nativeEl) return;
  const session = (navigator as AudioSessionNavigator).audioSession;
  if (!session || session.type === 'playback') return;
  try {
    session.type = 'playback';
  } catch {
    // Refused by this engine — `auto` still plays, just without the pin.
  }
}

// ── A song never ends ──────────────────────────────────────────────────────
// The pin does not survive the end of a song. When an audio element plays to its end and nothing
// else is playing, WebKit deactivates the audio session (`sessionWillEndPlayback` in
// MediaSessionManagerCocoa.mm, since iOS 17), whatever type the page declared. A foreground app
// gets it back with the next `play()`; an app in the background does not, because iOS will not
// activate a session for an app that is not already playing. So the next song waits, silent,
// until the app is opened again, while the lock screen shows it paused (WebKit bugs 261858 and
// 267606). A pause or a seek deactivates nothing in the background, hence the loop: a song
// reaching its end is, to WebKit, a seek back to its start, and that jump is where this store
// moves on, pausing first so the restarted song is not heard while the next one loads.

/**
 * How close to its start a jump has to land to be the loop coming round. The loop lands on 0; a
 * source still being positioned, or a seek of ours, never counts (see `cameRoundToStart`).
 */
const LOOP_START_WINDOW_S = 0.5;

/**
 * Whether the loop just brought the song back to its start: a jump from further in to its first
 * moments, on a source that has played. `seek` moves `lastPlayedPosition` along with it, so a seek
 * to the start, like Previous restarting the song, is never taken for the end.
 */
function cameRoundToStart(el: PlayerAudio): boolean {
  // Half the song at most, or one shorter than the window could never have been further in.
  const start =
    el.duration > 0 ? Math.min(LOOP_START_WINDOW_S, el.duration / 2) : LOOP_START_WINDOW_S;
  return sourceHasPlayed && el.currentTime < start && lastPlayedPosition >= start;
}

/** The song played to its end: what an `ended` event would have meant. */
function songFinished(el: PlayerAudio) {
  lastPlayedPosition = 0; // where the element is now, so the jump is not seen twice
  if (sleepTimerMode === 'end_of_track') {
    cancelSleepTimer();
    sourceFinished = true;
    localPause();
    currentTime = 0;
    updatePositionState();
    sync?.changed();
    return;
  }
  if (pendingPick()) {
    // The pick is what plays next, once its pre-flight answers; moving on would skip it.
    sourceFinished = true;
    el.pause();
    return;
  }
  if (repeatMode === 'one' && currentSong) {
    // Web `<audio>` already runs with `loop = true`, so keep playback flowing from 0:00.
    currentTime = 0;
    updatePositionState();
    reportPlay(currentSong);
    sync?.changed();
    return;
  }
  sourceFinished = true;
  if (!canAdvance()) {
    localPause();
    return;
  }
  if (!nativeEl && tryGaplessStandbyHandoff(el)) {
    return;
  }
  el.pause(); // a paused element that has not ended keeps the audio session
  nextTrack(); // with nothing to follow, the song stays loaded, paused at its start
}

// ── Recovering a stream ────────────────────────────────────────────────────
// The pinned category keeps the audio session; it does not keep the page
// running. Once a hidden page stops being audible, WebKit holds its process
// awake for 10 more seconds (`audibleActivityClearDelay` in WebPageProxy.cpp)
// and then lets iOS suspend it, and a suspended page runs no script — nothing it
// scheduled can start the music again. So a stream that fails (a redeploy
// cutting the connection, Wi-Fi handing over to cellular, the proxy timing out)
// is reloaded from the same second, and a track that will not play is skipped,
// all inside that window. A stream stalled mid-track still counts as playing,
// which is why its watchdog can wait longer before stepping in.

/** Delay before each retry of a failed stream or station; together they leave most of the 10s window. */
const RETRY_DELAYS_MS = [1000, 3000];
/** How far a reloaded stream has to play past where it failed to earn its reloads back. */
const RETRY_BUDGET_RESET_S = 10;
/** Tracks skipped in a row before giving up: by then it is the server that is gone, not a file. */
const MAX_SKIPS_IN_A_ROW = 3;
/** How long a playing or loading stream may wait for data before it is reloaded. */
const STALL_TIMEOUT_MS = 10_000;
/** Delay before surfacing the buffering state so fast local loads and brief seeks never flash a spinner. */
const BUFFERING_DELAY_MS = 300;
/**
 * How late a recovery may fire and still act. Later than this the page was suspended in between,
 * and starting the music whenever the app is next opened — minutes or hours on — would be a
 * surprise, not a recovery; the player gives up instead, paused at the second it reached.
 */
const RECOVERY_LATE_MS = 5000;

function clearRecovery() {
  if (recoveryTimer !== null) clearTimeout(recoveryTimer);
  if (stallTimer !== null) clearTimeout(stallTimer);
  recoveryTimer = null;
  stallTimer = null;
}

function clearBuffering() {
  if (bufferingTimer !== null) clearTimeout(bufferingTimer);
  bufferingTimer = null;
  bufferingVisible = false;
}

/** Surface `'buffering'` only if audio frames do not arrive within `BUFFERING_DELAY_MS`. */
function scheduleBuffering() {
  if (
    !wantsPlayback ||
    reconnecting ||
    playbackFailed ||
    bufferingVisible ||
    bufferingTimer !== null
  )
    return;
  const gen = loadGeneration;
  bufferingTimer = setTimeout(() => {
    bufferingTimer = null;
    if (typeof document === 'undefined') return;
    if (wantsPlayback && gen === loadGeneration && !reconnecting && !playbackFailed) {
      bufferingVisible = true;
    }
  }, BUFFERING_DELAY_MS);
}

/** Arm the stall watchdog for either a hanging initial load or a mid-track stall. */
function armStallWatchdog(reset = false) {
  const el = audioEl;
  if (!el || !wantsPlayback) return;
  if (!reset && stallTimer !== null) return;
  if (stallTimer !== null) clearTimeout(stallTimer);
  stallTimer = afterDelay(STALL_TIMEOUT_MS, () => {
    stallTimer = null;
    if (!el.paused && !recoverStream()) stopTrying();
  });
}

function currentPlaybackStatus(): PlaybackStatus {
  const remote = remoteView();
  if (remote) {
    if (!remote.song) return 'idle';
    return remote.isPlaying ? 'playing' : 'paused';
  }
  if (!currentSong) return 'idle';
  if (playbackFailed) return 'failed';
  if (reconnecting) return 'reconnecting';
  if (bufferingVisible) return 'buffering';
  return isPlaying ? 'playing' : 'paused';
}

/** Run `action` after `delayMs`, unless playback was paused, moved on, or slept through it. */
function afterDelay(delayMs: number, action: () => void): ReturnType<typeof setTimeout> {
  const gen = loadGeneration;
  const due = Date.now() + delayMs;
  return setTimeout(() => {
    if (typeof document === 'undefined') return;
    if (!wantsPlayback || gen !== loadGeneration) return;
    if (Date.now() - due > RECOVERY_LATE_MS) stopTrying();
    else action();
  }, delayMs);
}

/** Point the element at the stream it already had, at the second it last played. */
function reloadSource(el: PlayerAudio, song: PlayerSong) {
  sourceFinished = false;
  sourceHasPlayed = false;
  sourceNeedsReload = false;
  if (sourceIsConverted) {
    el.src = convertedStreamUrl(song.streamUrl);
  } else if (isTranscodedStreamUrl(el.src)) {
    const source = streamSourceFor(song);
    sourceIsConverted = source.converted;
    el.src = source.url;
  } else {
    el.src = song.streamUrl;
  }
  el.load();
  // Before metadata arrives this is the start position, as in `fallBackToConverted`.
  if (lastPlayedPosition > 0) el.currentTime = lastPlayedPosition;
}

/**
 * The stream failed, or stopped delivering, while the listener wants sound: reload it from the
 * same second a couple of times, then move on to the next track. Returns false once both are used
 * up, which leaves the failure to be reported.
 */
function recoverStream(): boolean {
  const el = audioEl;
  const song = currentSong;
  if (!el || !song || !wantsPlayback) return false;
  if (trackRetries < RETRY_DELAYS_MS.length) {
    const delay = RETRY_DELAYS_MS[trackRetries];
    trackRetries += 1;
    retriedFrom = lastPlayedPosition;
    reconnecting = true;
    playbackFailed = false;
    clearBuffering();
    if (recoveryTimer !== null) clearTimeout(recoveryTimer);
    recoveryTimer = afterDelay(delay, () => {
      reloadSource(el, song);
      void playElement();
    });
    return true;
  }
  if (skipsInARow >= MAX_SKIPS_IN_A_ROW || !canAdvance()) return false;
  skipsInARow += 1;
  toast.error('Skipped a track', { description: cannotPlay(song) });
  nextTrack(); // the player moving on, not someone pressing Next: nothing to claim or steer
  return true;
}

/** Out of retries, or slept through them: report it and leave the song paused where it got to. */
function stopTrying() {
  const song = currentSong;
  clearRecovery();
  clearBuffering();
  reconnecting = false;
  wantsPlayback = false;
  sourceNeedsReload = true;
  if (audioEl && !audioEl.paused) audioEl.pause();
  isPlaying = false;
  setPlaybackState('paused');
  playbackFailed = true;
  if (song) {
    toast.error('Playback failed', {
      description: cannotPlay(song),
      action: { label: 'Retry', onClick: () => retry() }
    });
  }
}

function cannotPlay(song: PlayerSong): string {
  return isCatalogSong(song)
    ? `No full version found for "${song.title}".`
    : `Could not play "${song.title}".`;
}

// ── Formats this browser cannot play ───────────────────────────────────────
// A song whose file this browser cannot play as it is (Ogg Opus in Safari) streams decoded by the
// server instead; see `#lib/audio-formats.ts`. Every other song, and every song in a browser
// that can play it, streams as the original file.

/** `MediaError` codes, spelled out because the global is absent outside a browser. */
const MEDIA_ERR_DECODE = 3;
const MEDIA_ERR_SRC_NOT_SUPPORTED = 4;
/** `HTMLMediaElement.HAVE_METADATA`, for the same reason. */
const HAVE_METADATA = 1;

function unplayableFormats(): UnplayableFormats {
  if (!unplayable) {
    let storage: Storage | null = null;
    try {
      storage = window.localStorage;
    } catch {
      // Storage blocked: the record lasts for this page only.
    }
    unplayable = createUnplayableFormats(storage, navigator.userAgent ?? '');
  }
  return unplayable;
}

/** Whether the device keeps this song's file. The downloads store, which imports this one, sets it. */
let isDownloaded: (songId: number) => boolean = () => false;

/** Throttles repeated cellular transcode fallback warnings within a session. */
let transcodeFallbackWarned = false;

function typeCheck(): ((type: string) => string) | null {
  const el = audioEl;
  return el && typeof el.canPlayType === 'function' ? (type) => el.canPlayType(type) : null;
}

/** The URL of `song` at full quality: the file as it is, unless this browser cannot play it. */
function originalSourceFor(song: PlayerSong): {
  url: string;
  converted: boolean;
} {
  return !isCatalogSong(song) && needsConversion(song.format, typeCheck(), unplayableFormats())
    ? { url: convertedStreamUrl(song.streamUrl), converted: true }
    : { url: song.streamUrl, converted: false };
}

/**
 * The URL to load for `song` here: transcoded while a quality cap applies, else the original. A
 * downloaded song is never capped: the device finds its file by the URL it was downloaded from.
 */
function streamSourceFor(song: PlayerSong): {
  url: string;
  converted: boolean;
} {
  const activeQuality = playbackQualityStore.activeQuality;
  if (activeQuality !== 'original' && !isCatalogSong(song) && !isDownloaded(song.id)) {
    const codec = preferredTranscodeFormat({
      platform: nativePlatform(),
      userAgent: typeof navigator !== 'undefined' ? (navigator.userAgent ?? '') : '',
      canPlayType: typeCheck()
    });
    return {
      url: transcodedStreamUrl(
        song.streamUrl,
        codec,
        activeQuality,
        playbackQualityStore.skipSmallerFiles
      ),
      converted: false
    };
  }
  return originalSourceFor(song);
}

/** Point the element at `song`'s source (see `streamSourceFor`) and start loading it. */
function loadSource(el: PlayerAudio, song: PlayerSong) {
  sourceFinished = false;
  const source = streamSourceFor(song);
  sourceIsConverted = source.converted;
  suspectedFormat = null;
  clearRecovery();
  clearBuffering();
  reconnecting = false;
  playbackFailed = false;
  lastPlayedPosition = 0;
  sourceHasPlayed = false;
  sourceNeedsReload = false;
  trackRetries = 0;
  el.src = source.url;
  el.load();
  if (wantsPlayback) {
    scheduleBuffering();
    armStallWatchdog();
  }
}

/**
 * After the original file failed to load or decode, load the decoded stream instead, from the same
 * second and in the same play state. Returns false when there is nothing to fall back to, which
 * leaves the failure to be reported.
 *
 * A failure before any metadata arrived may be the format rather than this file, and a format
 * this browser cannot play should send the rest of the queue straight to decoded streams. The same
 * error code reports an HTTP failure of the original (a 404, a proxy timeout), which says nothing
 * about the format, and remembering a format wrongly would convert every song in it from then on.
 * So the format is only suspected here, and remembered once the original proves reachable and the
 * decoded stream loads (`confirmSuspectedFormat`).
 *
 * A transcoded stream that fails says nothing about the file, so that falls back to the original.
 */
function fallBackToConverted(): boolean {
  const el = audioEl;
  const song = currentSong;
  if (!el || !song || sourceIsConverted || isCatalogSong(song)) return false;
  const code = el.error?.code;
  // A network failure is not the format's fault; converting would not help.
  if (code !== MEDIA_ERR_DECODE && code !== MEDIA_ERR_SRC_NOT_SUPPORTED) return false;

  const wasTranscoded = isTranscodedStreamUrl(el.src);
  if (wasTranscoded && playbackQualityStore.isCellular && !transcodeFallbackWarned) {
    transcodeFallbackWarned = true;
    toast.warning('Streaming original quality', {
      id: 'transcode-fallback',
      description:
        'Transcoding failed, so playback switched to the original file, which uses more mobile data.'
    });
  }
  const fallback = wasTranscoded
    ? originalSourceFor(song)
    : { url: convertedStreamUrl(song.streamUrl), converted: true };
  suspectedFormat =
    !wasTranscoded && song.format && !(duration > 0)
      ? {
          songId: song.id,
          format: song.format,
          originalReachable: fetch(song.streamUrl, {
            headers: { Range: 'bytes=0-0' }
          }).then(
            (res) => res.ok,
            () => false
          )
        }
      : null;
  // On a hidden page `currentTime` stands still. A source that has not played yet has only that one,
  // where a start time still waits.
  const position = sourceHasPlayed ? lastPlayedPosition : currentTime;
  sourceIsConverted = fallback.converted;
  sourceHasPlayed = false;
  lastPlayedPosition = position;
  el.src = fallback.url;
  el.load();
  if (position > 0) el.currentTime = position;
  if (wantsPlayback) void playElement();
  return true;
}

/** The decoded stream of a suspected format loaded: remember the format if its original was reachable. */
function confirmSuspectedFormat() {
  const suspect = suspectedFormat;
  if (!suspect || !sourceIsConverted || currentSong?.id !== suspect.songId) return;
  suspectedFormat = null;
  void suspect.originalReachable.then((reachable) => {
    if (reachable) unplayableFormats().add(suspect.format);
  });
}

// ── Web Audio Dual-Deck ReplayGain, Equalizer & Crossfade Pipeline ─────────
// Routes each browser HTMLAudioElement deck through 10 ISO BiquadFilterNodes (lowshelf at 31 Hz,
// peaking filters from 62 Hz to 8 kHz, highshelf at 16 kHz) and its own output GainNode on a shared
// AudioContext so per-track linear ReplayGain (both attenuation and boost with anti-clipping peak
// limiting), equalizer shaping, and equal-power crossfade ramps apply independently to outgoing and
// incoming tracks without modifying source files or server streams. Connected lazily when
// normalization, the equalizer, or crossfade is enabled; once `createMediaElementSource` binds an
// `<audio>` element it stays bound for the element's lifetime, so disabling EQ/normalization or
// activating AirPlay zeroes all filter gains and falls back to unity `GainNode` gain
// (`1 * volumeState`) rather than recreating the element mid-track.
let audioCtx: AudioContext | null = null;
const deckGainNodes = new WeakMap<PlayerAudio, GainNode>();
const deckEqFilterChains: BiquadFilterNode[][] = [];
let webAudioUnavailable = false;
let airPlayWireless = false;

/** Standby deck preloading and active crossfade state (web only; native uses its own engine). */
const PRELOAD_LEAD_SECONDS = 15;
/** Before any preload or crossfade of the next song starts. */
const ENDS_SOON_SECONDS = 30;
/** From the element's own reports, because `currentTime` stands still while the page is hidden. */
let endsSoon = $state(false);
const CROSSFADE_TICK_MS = 50;

interface StandbyDeckState {
  el: PlayerAudio | null;
  song: PlayerSong;
  queueIndex: number;
  url: string;
  converted: boolean;
  preflightPromise?: Promise<Response>;
  /** Ends the catalog lookup this deck waits for. */
  lookup?: AbortController;
  ready: boolean;
  failed: boolean;
}

interface ActiveCrossfade {
  outgoingEl: PlayerAudio;
  incomingEl: PlayerAudio;
  outgoingSong: PlayerSong;
  outgoingIndex: number;
  incomingSong: PlayerSong;
  incomingIndex: number;
  durationSeconds: number;
  startedAtMs: number;
  timer: ReturnType<typeof setInterval> | null;
}

let standbyAudioEl: PlayerAudio | null = null;
let standby: StandbyDeckState | null = null;
let activeCrossfade: ActiveCrossfade | null = null;

function ensureWebAudioGain(el: PlayerAudio): GainNode | null {
  if (nativeEl || webAudioUnavailable || airPlayWireless || typeof window === 'undefined') {
    return null;
  }
  const existing = deckGainNodes.get(el);
  if (existing) return existing;
  const AudioContextCtor = window.AudioContext;
  if (typeof AudioContextCtor !== 'function') {
    webAudioUnavailable = true;
    return null;
  }
  try {
    const ctx = audioCtx ?? new AudioContextCtor();
    if (
      typeof ctx.createMediaElementSource !== 'function' ||
      typeof ctx.createGain !== 'function'
    ) {
      webAudioUnavailable = true;
      if (!audioCtx) void ctx.close?.().catch(() => {});
      return null;
    }
    const source = ctx.createMediaElementSource(el as HTMLAudioElement);
    const gain = ctx.createGain();
    const filters: BiquadFilterNode[] = [];
    if (typeof ctx.createBiquadFilter === 'function') {
      let previous: AudioNode = source;
      for (const band of EQUALIZER_BANDS) {
        const filter = ctx.createBiquadFilter();
        filter.type = band.filterType;
        filter.frequency.value = band.frequency;
        if (band.filterType === 'peaking') {
          filter.Q.value = EQUALIZER_PEAKING_Q;
        }
        filter.gain.value = 0;
        previous.connect(filter);
        previous = filter;
        filters.push(filter);
      }
      previous.connect(gain);
    } else {
      source.connect(gain);
    }
    gain.connect(ctx.destination);
    audioCtx = ctx;
    deckGainNodes.set(el, gain);
    if (filters.length === EQUALIZER_BANDS.length) {
      deckEqFilterChains.push(filters);
    }
    return gain;
  } catch {
    webAudioUnavailable = true;
    return null;
  }
}

function applyEqualizerFilters() {
  const active = playbackSettingsStore.equalizerEnabled && !airPlayWireless;
  const bands = playbackSettingsStore.equalizerBands;
  for (const chain of deckEqFilterChains) {
    for (let i = 0; i < chain.length; i++) {
      chain[i].gain.value = active ? clampBandGainDb(bands[i] ?? 0) : 0;
    }
  }
}

function applyDeckGain(el: PlayerAudio, baseGain: number, forceWebAudio = false) {
  const eqActive = playbackSettingsStore.equalizerEnabled && !airPlayWireless;
  const eqHeadroom = eqActive
    ? computeEqualizerHeadroomLinear(playbackSettingsStore.equalizerBands, true)
    : 1;
  const effective = Math.max(0, baseGain * eqHeadroom);
  const wantsWebAudio =
    (forceWebAudio || playbackSettingsStore.enabled || playbackSettingsStore.equalizerEnabled) &&
    !airPlayWireless;

  if (wantsWebAudio) ensureWebAudioGain(el);

  const node = deckGainNodes.get(el);
  if (node) {
    applyEqualizerFilters();
    el.volume = 1;
    node.gain.value = effective;
    if (audioCtx?.state === 'suspended' && !el.paused) {
      void audioCtx.resume().catch(() => {});
    }
    return;
  }

  // No audio graph, so no boost to leave headroom for.
  el.volume = Math.max(0, Math.min(1, baseGain));
}

function applyCrossfadeGains(fade: ActiveCrossfade, progress: number) {
  const { outgoing, incoming } = equalPowerGains(progress);
  const outgoingTrackGain = trackGainFor(fade.outgoingSong, fade.outgoingIndex);
  const incomingTrackGain = trackGainFor(fade.incomingSong, fade.incomingIndex);
  applyDeckGain(fade.outgoingEl, volumeState * outgoingTrackGain * outgoing, true);
  applyDeckGain(fade.incomingEl, volumeState * incomingTrackGain * incoming, true);
}

function applyCurrentGain() {
  const el = audioEl;
  if (!el) return;

  if (nativeEl) {
    el.volume = volumeState;
    return;
  }

  if (activeCrossfade) {
    const elapsed = Math.max(0, (Date.now() - activeCrossfade.startedAtMs) / 1000);
    const progress = Math.min(1, elapsed / activeCrossfade.durationSeconds);
    applyCrossfadeGains(activeCrossfade, progress);
    return;
  }

  const nextGain = currentSong && !airPlayWireless ? trackGainFor(currentSong, queueIndex) : 1;
  applyDeckGain(el, volumeState * nextGain);
}

function detachDeck(el: PlayerAudio) {
  el.pause();
  el.removeAttribute('src');
  el.load();
  el.loop = true;
}

function resetStandbyDeck() {
  const prev = standby;
  prev?.lookup?.abort();
  standby = null;
  if (standbyAudioEl && standbyAudioEl !== activeCrossfade?.outgoingEl) {
    if (prev || standbyAudioEl.src) {
      detachDeck(standbyAudioEl);
    }
  }
}

function stopCrossfade(resetActiveGain: boolean) {
  const fade = activeCrossfade;
  if (!fade) return;
  activeCrossfade = null;
  if (fade.timer !== null) {
    clearInterval(fade.timer);
  }
  const outgoingNode = deckGainNodes.get(fade.outgoingEl);
  if (outgoingNode) outgoingNode.gain.value = 0;
  detachDeck(fade.outgoingEl);
  if (resetActiveGain) applyCurrentGain();
}

function cancelCrossfade() {
  stopCrossfade(true);
}

function nextQueueTarget(): { song: PlayerSong; index: number } | null {
  if (repeatMode === 'one' || queueIndex < 0 || queue.length === 0) return null;
  if (queueIndex < queue.length - 1) {
    return { song: queue[queueIndex + 1], index: queueIndex + 1 };
  }
  if (repeatMode === 'all') {
    return { song: queue[0], index: 0 };
  }
  return null;
}

function isStandbyMatchingTarget(
  state: StandbyDeckState | null,
  target: { song: PlayerSong; index: number } | null
): state is StandbyDeckState {
  if (!state || !target || state.failed) return false;
  return (
    state.song.id === target.song.id &&
    state.song.streamUrl === target.song.streamUrl &&
    state.queueIndex === target.index
  );
}

function maybePreloadNextTrack(activeEl: PlayerAudio) {
  if (nativeEl || airPlayWireless || !wantsPlayback || !currentSong || activeCrossfade) return;
  if (pendingPick()) return; // the pick follows this song, not the queue's next
  if (!transitionsAvailable()) return;
  if (!Number.isFinite(activeEl.duration) || activeEl.duration <= 0) return;
  const remaining = activeEl.duration - activeEl.currentTime;
  const preloadLead = Math.max(PRELOAD_LEAD_SECONDS, playbackSettingsStore.crossfadeSeconds + 5);
  if (remaining <= 0 || remaining > preloadLead) return;

  const target = nextQueueTarget();
  if (!target || !canPlay(target.song)) return;

  const source = streamSourceFor(target.song);
  if (isStandbyMatchingTarget(standby, target) && standby.url === source.url) return;

  const nextStandby: StandbyDeckState = {
    el: null,
    song: target.song,
    queueIndex: target.index,
    url: source.url,
    converted: source.converted,
    ready: false,
    failed: false
  };
  standby?.lookup?.abort();
  standby = nextStandby;

  const beginLoad = () => {
    if (standby !== nextStandby) return;
    const deck = ensureStandbyAudioEl();
    if (!deck) {
      nextStandby.failed = true;
      return;
    }
    nextStandby.el = deck;
    deck.preload = 'auto';
    deck.defaultPlaybackRate = playbackRateState;
    deck.playbackRate = playbackRateState;
    deck.src = source.url;
    deck.load();
    if (typeof deck.readyState === 'number' && deck.readyState >= HAVE_METADATA) {
      nextStandby.ready = true;
    }
  };

  if (document.hidden || offlineStore.active) {
    beginLoad();
    return;
  }

  if (isCatalogSong(target.song)) {
    nextStandby.lookup = new AbortController();
    void catalogPreflight(target.song, nextStandby.lookup.signal).then((failure) => {
      if (standby !== nextStandby) return;
      if (failure) {
        nextStandby.failed = true;
        return;
      }
      beginLoad();
    });
    return;
  }

  const preflightPromise = fetch(target.song.streamUrl, {
    headers: { Range: 'bytes=0-0' }
  });
  nextStandby.preflightPromise = preflightPromise;
  void preflightPromise.then(
    (res) => {
      if (standby !== nextStandby) return;
      if (!res.ok) {
        nextStandby.failed = true;
        return;
      }
      beginLoad();
    },
    () => {
      if (standby !== nextStandby) return;
      nextStandby.failed = true;
    }
  );
}

function promoteStandbyDeck(
  outgoingEl: PlayerAudio,
  readyStandby: StandbyDeckState,
  crossfadeDuration: number
): boolean {
  const incomingEl = readyStandby.el;
  if (!incomingEl) return false;
  const incomingSong = readyStandby.song;
  const incomingIndex = readyStandby.queueIndex;
  const outgoingSong = currentSong;
  const outgoingIndex = queueIndex;

  if (crossfadeDuration > 0 && outgoingSong) {
    const outgoingGain = ensureWebAudioGain(outgoingEl);
    const incomingGain = ensureWebAudioGain(incomingEl);
    if (!outgoingGain || !incomingGain) return false;
  }

  standby = null;
  audioEl = incomingEl;
  standbyAudioEl = outgoingEl;

  supersedeLoad();
  pendingLoad = null;
  queueIndex = incomingIndex;
  currentSong = incomingSong;
  arrival = { song: currentSong, step: 'next' };
  sourceIsConverted = readyStandby.converted;
  suspectedFormat = null;
  sourceFinished = false;
  sourceHasPlayed = false;
  sourceNeedsReload = false;
  trackRetries = 0;
  skipsInARow = 0;
  lastPlayedPosition = 0;
  currentTime = 0;
  duration =
    Number.isFinite(incomingEl.duration) && incomingEl.duration > 0 ? incomingEl.duration : 0;
  clearRecovery();
  clearBuffering();
  reconnecting = false;
  playbackFailed = false;

  incomingEl.defaultPlaybackRate = playbackRateState;
  incomingEl.playbackRate = playbackRateState;
  incomingEl.currentTime = 0;

  if (crossfadeDuration > 0 && outgoingSong) {
    outgoingEl.loop = false; // it plays out under the fade; `detachDeck` turns the loop back on
    const fade: ActiveCrossfade = {
      outgoingEl,
      incomingEl,
      outgoingSong,
      outgoingIndex,
      incomingSong,
      incomingIndex,
      durationSeconds: crossfadeDuration,
      startedAtMs: Date.now(),
      timer: null
    };
    activeCrossfade = fade;
    applyCrossfadeGains(fade, 0);
    // eslint-disable-next-line local/no-bare-poll -- audio crossfade ramp must continue while the page is hidden
    fade.timer = setInterval(() => {
      if (activeCrossfade !== fade) return;
      const elapsed = Math.max(0, (Date.now() - fade.startedAtMs) / 1000);
      const progress = Math.min(1, elapsed / fade.durationSeconds);
      applyCrossfadeGains(fade, progress);
      if (progress >= 1) cancelCrossfade();
    }, CROSSFADE_TICK_MS);
  } else {
    detachDeck(outgoingEl);
    applyCurrentGain();
  }

  updateMediaMetadata(incomingSong);
  updatePositionState();
  refreshActionHandlers();
  void playElement().then((outcome) => {
    if (outcome !== 'played' && activeCrossfade?.incomingEl === incomingEl) {
      cancelCrossfade();
    }
  });
  reportPlay(incomingSong);
  maybePrefetchRadio();
  warmNextCatalogSong();
  sync?.changed();
  return true;
}

function tryGaplessStandbyHandoff(outgoingEl: PlayerAudio): boolean {
  if (nativeEl || activeCrossfade) return false;
  const target = nextQueueTarget();
  if (!isStandbyMatchingTarget(standby, target) || !standby.el) {
    return false;
  }
  if (!standby.ready && standby.el.readyState < HAVE_METADATA) return false;
  return promoteStandbyDeck(outgoingEl, standby, 0);
}

function maybeStartCrossfade(activeEl: PlayerAudio) {
  if (nativeEl || airPlayWireless || !wantsPlayback || activeCrossfade || !currentSong) return;
  if (pendingPick()) return;
  if (sleepTimerMode === 'end_of_track') return; // the next song must not start
  if (!Number.isFinite(activeEl.duration) || activeEl.duration <= 0) return;
  const target = nextQueueTarget();
  if (!isStandbyMatchingTarget(standby, target) || !standby.el) return;
  if (!standby.ready && standby.el.readyState < HAVE_METADATA) return;

  const effective = resolveCrossfadeSeconds({
    crossfadeSeconds: playbackSettingsStore.crossfadeSeconds,
    preserveAlbumGapless: playbackSettingsStore.preserveAlbumGapless,
    repeatMode,
    shuffleOn,
    currentAlbum: currentSong.album,
    nextAlbum: standby.song.album,
    currentDurationSeconds: activeEl.duration,
    nextDurationSeconds: standby.el.duration,
    airPlayWireless
  });
  if (effective <= 0) return;

  // In seconds of listening: a sped-up song reaches its end sooner.
  const remaining = (activeEl.duration - activeEl.currentTime) / (activeEl.playbackRate || 1);
  if (remaining <= 0 || remaining > effective) return;

  promoteStandbyDeck(activeEl, standby, Math.min(effective, remaining));
}

function onNormalizationSettingsChanged() {
  untrack(() => {
    if (playbackSettingsStore.crossfadeSeconds === 0 && activeCrossfade) {
      cancelCrossfade();
    }
    applyCurrentGain();
    if (nativeEl) {
      if (currentSong) nativeEl.setMetadata(nativeTrack(currentSong, queueIndex));
      syncNativeQueue();
    }
  });
}

function onEqualizerSettingsChanged() {
  untrack(() => {
    applyCurrentGain();
    if (nativeEl) {
      nativeEl.setEqualizer(
        playbackSettingsStore.equalizerEnabled,
        playbackSettingsStore.equalizerBands
      );
    }
  });
}

playbackSettingsStore.subscribe(onNormalizationSettingsChanged);
playbackSettingsStore.subscribeEqualizer(onEqualizerSettingsChanged);

function attachDeckListeners(el: PlayerAudio) {
  el.addEventListener('loadedmetadata', () => {
    if (el === standbyAudioEl && standby?.el === el) {
      standby.ready = true;
      return;
    }
    if (el !== audioEl) return;
    duration = el.duration;
    updatePositionState();
    confirmSuspectedFormat();
    sync?.changed(); // the session learns the track's length
  });
  el.addEventListener('seeking', () => {
    if (el !== audioEl) return;
    if (cameRoundToStart(el)) songFinished(el);
  });
  el.addEventListener('error', () => {
    if (el === standbyAudioEl && standby?.el === el) {
      standby.failed = true;
      standby.ready = false;
      return;
    }
    if (el !== audioEl) return;
    stopRaf();
    isPlaying = false;
    clearBuffering();
    if (stallTimer !== null) {
      clearTimeout(stallTimer);
      stallTimer = null;
    }
    if (fallBackToConverted()) return;
    if (recoverStream()) return;
    stopTrying();
    // Its `play` event already told the session this track was playing: say once that it is not.
    sync?.changed();
  });
  el.addEventListener('loadstart', () => {
    if (el !== audioEl || !wantsPlayback) return;
    scheduleBuffering();
    armStallWatchdog();
  });
  el.addEventListener('canplay', () => {
    if (el === standbyAudioEl && standby?.el === el) {
      standby.ready = true;
      return;
    }
    if (el !== audioEl) return;
    clearBuffering();
  });
  el.addEventListener('timeupdate', () => {
    if (el !== audioEl) return;
    // Before metadata the element reports the position it is resetting from, not a real one.
    if (el.readyState < HAVE_METADATA) return;
    // `seeking` has normally seen the loop come round already; this catches an engine that loops
    // without one, or a position read before the loop's seek was announced.
    if (cameRoundToStart(el)) {
      songFinished(el);
      return;
    }
    lastPlayedPosition = el.currentTime;
    endsSoon = el.duration - el.currentTime < ENDS_SOON_SECONDS;
    if (trackRetries > 0 && lastPlayedPosition > retriedFrom + RETRY_BUDGET_RESET_S) {
      trackRetries = 0;
    }
    if (currentSong && !isCatalogSong(currentSong)) {
      const qualified = scrobbleTracker.recordProgress(
        currentSong.id,
        el.currentTime,
        el.duration,
        !el.paused && !el.error
      );
      if (qualified) {
        dispatchScrobble(qualified.songId, qualified.playedAtUtc, qualified.listenedSeconds);
      }
    }
    maybePreloadNextTrack(el);
    maybeStartCrossfade(el);
  });
  el.addEventListener('playing', () => {
    if (el !== audioEl) return;
    // Where this source starts is no jump, wherever the one before it had got to.
    if (!sourceHasPlayed) lastPlayedPosition = el.currentTime;
    sourceHasPlayed = true;
    if (isTranscodedStreamUrl(el.src)) {
      transcodeFallbackWarned = false;
    }
    skipsInARow = 0;
    reconnecting = false;
    playbackFailed = false;
    clearRecovery(); // a stall that came back by itself needs no reload
    clearBuffering();
  });
  el.addEventListener('waiting', () => {
    if (el !== audioEl || !wantsPlayback) return;
    scheduleBuffering();
    armStallWatchdog(true);
  });
  el.addEventListener('play', () => {
    if (el !== audioEl) return;
    isPlaying = true;
    setPlaybackState('playing');
    startRaf();
    sync?.changed();
  });
  el.addEventListener('pause', () => {
    if (el !== audioEl) return;
    stopRaf();
    clearBuffering();
    if (stallTimer !== null) {
      clearTimeout(stallTimer);
      stallTimer = null;
    }
    isPlaying = false;
    setPlaybackState('paused');
    // The rAF stops here, so commit the exact paused position (the throttled
    // loop may have last written it up to TIME_WRITE_INTERVAL_MS ago).
    currentTime = el.currentTime;
    sync?.changed();
  });
}

function createWebAudioElement(): PlayerAudio {
  const el: PlayerAudio = new Audio();
  el.preload = 'metadata';
  el.loop = true; // a song's end is the jump back to its start (see `songFinished`)
  el.volume = volumeState;
  // `defaultPlaybackRate` is what a new `src` resets `playbackRate` to, so
  // keeping both in sync makes the chosen speed survive track changes.
  el.defaultPlaybackRate = playbackRateState;
  el.playbackRate = playbackRateState;
  el.preservesPitch = true;

  if (typeof window !== 'undefined' && 'WebKitPlaybackTargetAvailabilityEvent' in window) {
    el.setAttribute('x-webkit-airplay', 'allow');
    el.addEventListener('webkitplaybacktargetavailabilitychanged', (event) => {
      if (el !== audioEl) return;
      airPlayAvailable = (event as Event & { availability?: string }).availability === 'available';
    });
    el.addEventListener('webkitcurrentplaybacktargetiswirelesschanged', () => {
      if (el !== audioEl) return;
      airPlayWireless = Boolean(
        (
          el as HTMLAudioElement & {
            webkitCurrentPlaybackTargetIsWireless?: boolean;
          }
        ).webkitCurrentPlaybackTargetIsWireless
      );
      if (airPlayWireless) {
        cancelCrossfade();
        resetStandbyDeck();
      }
      applyCurrentGain();
    });
  }

  attachDeckListeners(el);
  return el;
}

function ensureStandbyAudioEl(): PlayerAudio | null {
  if (!browser || nativeEl) return null;
  if (!standbyAudioEl) {
    standbyAudioEl = createWebAudioElement();
  }
  return standbyAudioEl;
}

/**
 * Own the audio element imperatively rather than rendering it in a component.
 * A DOM-rendered `<audio>` is subject to Svelte's reconciliation: re-renders
 * that touch its subtree (e.g. closing the in-page TrackPanel) recreate/
 * re-initialize it, which makes the player reload the stream from byte 0 —
 * audible as a re-buffer/stutter mid-playback. An element from `new Audio()`
 * never enters the rendered tree, so no re-render can disturb playback.
 */
function ensureAudioEl(): PlayerAudio | null {
  if (!browser) return null;
  if (audioEl) return audioEl;
  ensureQualitySubscription();

  const native = createNativeAudio();
  let el: PlayerAudio;
  if (native) {
    el = native;
    el.preload = 'metadata';
    el.loop = true;
    el.volume = volumeState;
    el.defaultPlaybackRate = playbackRateState;
    el.playbackRate = playbackRateState;
    el.preservesPitch = true;
    native.onRemote = remoteCommand;
    nativeEl = native;
    airPlayAvailable = native.hasRoutePicker && native.routePickerKind === 'airplay';
    native.setEqualizer(
      playbackSettingsStore.equalizerEnabled,
      playbackSettingsStore.equalizerBands
    );
    attachDeckListeners(el);
  } else {
    el = createWebAudioElement();
    initGoogleCast();
  }

  audioEl = el;
  applyCurrentGain();
  startWakeGuard();
  // Register once on the session-owned element; handlers re-evaluate queue
  // position each time they fire, and refreshActionHandlers() re-runs on load.
  refreshActionHandlers();
  return el;
}

/**
 * Playing, or asked to: true from the `play()` call on, not only once audio flows. An element whose
 * source failed is not — the media error steps fire `error` and reject the play, but never set
 * `paused` back, so `!paused` alone would call a dead track playing until the next load.
 */
function elementPlaying(): boolean {
  return audioEl !== null && !audioEl.paused && !audioEl.error;
}

/** How a `play()` went: an autoplay refusal (`blocked`) is the one a caller may explain itself. */
export type PlayOutcome = 'played' | 'blocked' | 'failed';

/**
 * Start/resume playback on the store-owned element. Surfaces an autoplay block
 * (the one failure the media `error` event does NOT cover); genuine media/
 * network failures still flow through the `error` listener, and `AbortError`
 * (a newer load/pause superseding this play) is intentionally ignored.
 */
function attemptPlay(options: { quietBlock?: boolean } = {}): Promise<PlayOutcome> {
  miniPlayerDismissed = false; // any play intent brings the mini player back
  wantsPlayback = true;
  return playElement(options);
}

/** The element half of `attemptPlay`, which leaves a hidden mini player hidden. */
function playElement(options: { quietBlock?: boolean } = {}): Promise<PlayOutcome> {
  notifyLocalPlay();
  claimPlaybackAudioSession();
  const el = audioEl;
  if (!el) return Promise.resolve('failed');
  if (audioCtx && audioCtx.state === 'suspended') {
    void audioCtx.resume().catch(() => {});
  }
  applyCurrentGain();
  playbackFailed = false;
  if (
    wantsPlayback &&
    (!sourceHasPlayed || (typeof el.readyState === 'number' && el.readyState < 3))
  ) {
    scheduleBuffering();
    armStallWatchdog();
  }
  return el
    .play()
    .then((): PlayOutcome => {
      isPlaying = true;
      if (listenOwed === loadGeneration && currentSong) {
        listenOwed = null;
        reportPlay(currentSong);
      }
      return 'played';
    })
    .catch((err: unknown): PlayOutcome => {
      isPlaying = false;
      if (err instanceof DOMException && err.name === 'NotAllowedError') {
        wantsPlayback = false;
        reconnecting = false;
        clearRecovery();
        clearBuffering();
        // `quietBlock`: the caller explains it itself (a session sent here by another device).
        if (!options.quietBlock) {
          toast.error('Playback blocked', {
            description: 'Your browser blocked autoplay — press play to start.'
          });
        }
        sync?.changed(); // a claim may have said "playing"; nothing started, so say so
        return 'blocked';
      }
      return 'failed';
    });
}

/**
 * Every load, stop or restore that replaces the one before it starts here. The server drops a catalog
 * lookup that still waits its turn once nobody asks for it, so skipping through songs must hang up.
 */
function supersedeLoad(): number {
  catalogLookup?.abort();
  catalogLookup = null;
  return ++loadGeneration;
}

/** Load a fresh song onto the element and start playback (no queue changes). */
async function loadAndPlay(song: PlayerSong, step?: 'next' | 'previous') {
  if (!ensureAudioEl() || !audioEl) return;

  const reusedPreflight =
    standby &&
    !standby.el &&
    !standby.failed &&
    standby.preflightPromise &&
    standby.song.streamUrl === song.streamUrl
      ? standby.preflightPromise
      : null;

  cancelCrossfade();
  resetStandbyDeck();
  notifyLocalPlay();
  const gen = supersedeLoad();
  pendingLoad = { gen, songId: song.id };

  // The pre-flight turns a missing file into a clear toast while the old song keeps playing, but
  // it is an await between the decision to play and `play()`. In the background that gap is the
  // one place a hand-off can die: once a song finishes nothing is audible, and a slow round trip
  // to the server lets iOS stop treating the app as a player before the next song starts. So the
  // swap is synchronous while the page is hidden (Home Screen, another app, the lock screen), and
  // a missing file is reported by the element's own `error` event instead. The native shell always
  // swaps synchronously: the device may already be playing this track (it moves on by itself when
  // a song ends), and a failed pre-flight would leave the store on the song before it.
  if (!document.hidden && !nativeEl && !offlineStore.active) {
    if (isCatalogSong(song)) {
      catalogLookup = new AbortController();
      const failure = await catalogPreflight(song, catalogLookup.signal);
      if (gen !== loadGeneration) return;
      if (failure) {
        toast.error(failure.title, { description: failure.description });
        if (!moveOnFromUnplayable(song)) preflightFailed();
        return;
      }
    } else {
      try {
        const res = await (reusedPreflight ??
          fetch(song.streamUrl, { headers: { Range: 'bytes=0-0' } }));
        if (gen !== loadGeneration) return;
        if (!res.ok) {
          toast.error('Unable to play track', {
            description: 'The audio file could not be found on the server.'
          });
          preflightFailed();
          return;
        }
      } catch {
        if (gen !== loadGeneration) return;
        toast.error('Unable to play track', {
          description: 'Could not connect to the server.'
        });
        preflightFailed();
        return;
      }
    }
  }

  pendingLoad = null;
  currentSong = song;
  arrival = step ? { song: currentSong, step } : null;
  currentTime = 0;
  duration = 0;
  updateMediaMetadata(song);
  applyCurrentGain();
  refreshActionHandlers(); // queue position may have changed (next/prev availability)
  if (googleCast.connected) {
    audioEl.pause();
    isPlaying = false;
    void loadCurrentSongOnCast(song, 0, true);
    reportPlay(song);
    warmNextCatalogSong();
    return;
  }
  loadSource(audioEl, song);
  void attemptPlay();
  reportPlay(song);
  warmNextCatalogSong();
}

type CatalogEntry = PlayerSong & { catalogId: string };

async function catalogPreflight(
  song: CatalogEntry,
  signal: AbortSignal
): Promise<{ title: string; description?: string } | null> {
  const { ApiError, resolveCatalogFullSong } = cachedPlayerApi ?? (await loadPlayerApi());
  try {
    await resolveCatalogFullSong(song.catalogId, signal);
    return null;
  } catch (err) {
    const code = err instanceof ApiError ? err.code : null;
    if (code === 'not_found' || code === 'youtube_failed') {
      return { title: `No full version found for ${song.title}` };
    }
    return {
      title: `Unable to play ${song.title}`,
      description:
        err instanceof ApiError && err.message ? err.message : 'Could not connect to the server.'
    };
  }
}

function moveOnFromUnplayable(song: PlayerSong): boolean {
  if (queue[queueIndex]?.id !== song.id) return false;
  if (skipsInARow >= MAX_SKIPS_IN_A_ROW || !canAdvance()) return false;
  skipsInARow += 1;
  pendingLoad = null;
  nextTrack();
  return true;
}

/** How long to leave a server that was too busy to look ahead before asking again. */
const WARM_RETRY_MS = 15_000;
let warming: string | null = null;
let warmRetry: ReturnType<typeof setTimeout> | undefined;

/** Has the next song's audio found ahead of time, by the route that gives way to people who wait. */
function warmNextCatalogSong() {
  clearTimeout(warmRetry);
  const next = queue[queueIndex + 1];
  if (!next || !isCatalogSong(next) || warming !== null) return;
  const id = next.catalogId;
  warming = id;
  const run = (api: PlayerApiClient) =>
    api
      .warmCatalogSong(id)
      .then(({ started }) => {
        if (!started) warmRetry = setTimeout(warmNextCatalogSong, WARM_RETRY_MS);
      })
      .catch(() => {})
      .finally(() => {
        if (warming !== id) return;
        warming = null;
        // The listener moved on while this was asked: another song is next now.
        const after = queue[queueIndex + 1];
        if (after && isCatalogSong(after) && after.catalogId !== id) warmNextCatalogSong();
      });
  if (cachedPlayerApi) {
    void run(cachedPlayerApi);
  } else {
    void loadPlayerApi()
      .then(run)
      .catch(() => {
        if (warming === id) warming = null;
      });
  }
}

/**
 * The pick never reached the element: the queue points at it, but what is loaded (and playing, or
 * not) is still the song before it — and that, not the pick, is what the session is told.
 */
function preflightFailed() {
  pendingLoad = null;
  sync?.changed();
}

/** The pick whose pre-flight is on its way, while it is still the queue's current item. */
function pendingPick(): PlayerSong | null {
  if (pendingLoad === null || pendingLoad.gen !== loadGeneration) return null;
  const item = queue[queueIndex];
  return item !== undefined && item.id === pendingLoad.songId ? item : null;
}

/**
 * Drop the pick still in its pre-flight: its answer then finds a newer generation and goes no
 * further. The element keeps the song it had, and the queue goes back to it, so Next and Previous
 * step from the song that is here — the one the session is told about — not from one that never
 * arrived.
 *
 * Unless that song has ended (the auto-advance to the next one): going back to it would leave Play
 * replaying it from 0:00. The pick goes on the element instead, paused at its start, so Resume
 * plays it, and counts it then.
 */
function dropPendingLoad() {
  untrack(() => {
    if (pendingLoad === null || pendingLoad.gen !== loadGeneration) return;
    const pick = pendingPick();
    pendingLoad = null;
    supersedeLoad();
    const el = audioEl;
    if (sourceFinished && pick && el) {
      cuePaused(el, pick);
      return;
    }
    const at = currentSong ? songIndexNear(queue, currentSong.id, queueIndex) : -1;
    if (at >= 0 && at !== queueIndex) {
      queueIndex = at;
      refreshActionHandlers();
    }
  });
}

/** The song on the element was picked again: one still in its pre-flight must not take its place. */
function keepLoadedSong() {
  if (!sourceFinished) {
    dropPendingLoad();
    return;
  }
  // `dropPendingLoad` would put the pick on the element, in place of the song asked for.
  pendingLoad = null;
  supersedeLoad();
}

function cuePaused(el: PlayerAudio, song: PlayerSong) {
  currentSong = song;
  currentTime = 0;
  duration = 0;
  updateMediaMetadata(song);
  refreshActionHandlers();
  loadSource(el, song);
  listenOwed = loadGeneration;
}

/**
 * Fire-and-forget play reporting (feeds the overview's last-played / discover
 * shelves). Failures are expected for demo sessions (write-blocked) and
 * anonymous share playback — never let them disturb playback.
 *
 * It runs right after `play()`, in the task the browser has to get out of before it asks for the
 * audio, so nothing here may make the library re-derive: `notePlayed` only writes the play down,
 * and the songs store shows it once the track is under way.
 */
function reportPlay(song: PlayerSong) {
  if (isCatalogSong(song)) {
    scrobbleTracker.reset();
    return;
  }
  scrobbleTracker.startTrack(song.id);
  dispatchNowPlaying(song.id);
  if (offlineStore.active) return;
  if (cachedSongsStore && cachedPlayerApi) {
    cachedSongsStore.notePlayed(song.id);
    void cachedPlayerApi.reportSongPlayed(song.id).catch(() => {});
    return;
  }
  void Promise.all([loadSongsStore(), loadPlayerApi()])
    .then(([songsStore, api]) => {
      songsStore.notePlayed(song.id);
      return api.reportSongPlayed(song.id);
    })
    .catch(() => {});
}

function dispatchNowPlaying(songId: number) {
  void loadPlayerApi()
    .then((api) => api.reportScrobbleNowPlaying?.(songId))
    .catch(() => {});
}

function dispatchScrobble(songId: number, playedAtUtc: string, listenedSeconds: number) {
  void loadPlayerApi()
    .then((api) => api.submitScrobble?.(songId, playedAtUtc, listenedSeconds))
    .catch(() => {});
}

function canPlay(song: PlayerSong): boolean {
  return offlineStore.canPlay(song.id);
}

/**
 * Count survivors before each boundary, so duplicate tracks keep their exact place. When the
 * selected track disappears, its new index points at the next playable track (or past the end).
 */
function playableQueue(songs: PlayerSong[], index: number, block: QueuedBlock = NO_QUEUED) {
  if (!offlineStore.active) return { queue: songs, index, block };
  let at = index;
  let { from, end } = block;
  const kept = songs.filter((song, i) => {
    if (canPlay(song)) return true;
    if (i < index) at--;
    if (i < block.from) from--;
    if (i < block.end) end--;
    return false;
  });
  return { queue: kept, index: at, block: { from, end } };
}

/** Called by the layout effect when connectivity or the device's ready downloads change. */
function reconcileOfflineQueue() {
  if (!offlineStore.active) {
    untrack(refreshActionHandlers);
    return;
  }
  if (!queue.length) return;
  const changed = !queue.every(canPlay);
  untrack(() => {
    const pending = pendingPick();
    if (changed) {
      cancelCrossfade();
      resetStandbyDeck();
      const playable = playableQueue(queue, queueIndex, queuedBlock);
      queue = playable.queue;
      queueIndex = playable.index;
      queuedBlock = playable.block;
      if (unshuffledQueue) unshuffledQueue = unshuffledQueue.filter(canPlay);
    }
    const next = queue[queueIndex];
    if (!next) {
      stop();
      refreshActionHandlers();
    } else if (pending || !currentSong || !canPlay(currentSong)) {
      // A server pre-flight can't finish offline. Start the download synchronously, or leave
      // it cued at the start if the unavailable track was paused.
      if (pending || wantsPlayback || elementPlaying()) {
        void loadAndPlay(next, 'next');
      } else if (audioEl) {
        supersedeLoad();
        cuePaused(audioEl, next);
      }
    } else {
      refreshActionHandlers();
    }
    if (changed) sync?.changed();
  });
}

/**
 * Make `contextQueue` (or just `song`) the queue, positioned at `song`. Shuffled, `song` plays
 * first and the rest of the list follows in random order. `shuffle` left out means what the
 * source's scope remembers (off without one); either way the scope remembers what was played.
 */
function seedQueue(
  song: PlayerSong,
  contextQueue?: PlayerSong[],
  index?: number,
  { shuffle: asked, source = null }: StartQueueOptions = {}
) {
  const scope = source?.shuffleScope;
  cancelCrossfade();
  resetStandbyDeck();
  const shuffle = asked ?? (scope ? shufflePrefs.isOn(scope) : false);
  if (scope) shufflePrefs.set(scope, shuffle);
  queueSource = source;
  // The songs added by hand and not yet played carry over to the new list (Spotify's queue does).
  const pending =
    queueIndex >= 0 ? queuedSongs(queue, queueIndex, queuedBlock).filter(canPlay) : [];
  if (contextQueue && contextQueue.length > 0) {
    const at = index ?? contextQueue.findIndex((s) => s.id === song.id);
    if (shuffle) {
      queue = startShuffled(contextQueue, at >= 0 ? at : undefined);
      queueIndex = 0;
    } else {
      queue = contextQueue;
      queueIndex = at;
    }
  } else {
    queue = [song];
    queueIndex = 0;
  }
  if (pending.length > 0) {
    const carried = carryQueued(pending, queue, queueIndex);
    queue = carried.queue;
    queuedBlock = carried.block;
  } else {
    queuedBlock = { from: queueIndex + 1, end: queueIndex + 1 };
  }
  shuffleOn = shuffle;
  unshuffledQueue = shuffle && contextQueue && contextQueue.length > 0 ? contextQueue : null;

  // A deliberate pick re-seeds the station and revives an exhausted one: the user has just said
  // what they want to hear next, which is exactly the question the radio answers.
  radioSeedId = radioSeedFor(song);
  radioExhausted = false;
  skipsInARow = 0;
  maybePrefetchRadio();
}

/**
 * Play a song, optionally seeding the playback queue it belongs to so the
 * player can auto-advance and offer prev/next. Re-clicking the current song
 * toggles play/pause — this is the entry point for controls that show a
 * Play/Pause glyph for that song. Anything labelled Play or Shuffle, and a
 * row tap, uses `startQueue` instead. `index` defaults to the song's position
 * in `contextQueue`.
 */
async function playSong(
  song: PlayerSong,
  contextQueue?: PlayerSong[],
  index?: number,
  source?: PlaybackSource | null
) {
  if (!canPlay(song)) return;

  // The session's song on another device toggles THERE, like the glyph on screen promises.
  // Match streamUrl too so starting a public share stream does not toggle an in-app library session
  // that happens to share the same song id.
  const remote = remoteView();
  if (remote && remote.song?.id === song.id && remote.song?.streamUrl === song.streamUrl) {
    if (remote.isPlaying) {
      remote.pause();
    } else {
      remote.resume();
    }
    return;
  }
  if (!ensureAudioEl() || !audioEl) return;

  // A superseded device's paused leftovers are not "the loaded song": a pick starts it afresh.
  // Matching streamUrl keeps a share link distinct from a library track with the same song id.
  const toggles =
    !remote && currentSong?.id === song.id && currentSong?.streamUrl === song.streamUrl;
  // Pausing or resuming the loaded song from its row's glyph is not a new list: the queue stays as
  // it is, or the row's list would replace it (shuffled, when that list's setting is on).
  if (!toggles) {
    if (contextQueue && offlineStore.active) {
      const playable = playableQueue(
        contextQueue,
        index ?? contextQueue.findIndex((s) => s.id === song.id)
      );
      contextQueue = playable.queue;
      index = playable.index;
    }
    seedQueue(song, contextQueue, index, {
      source: source ?? null
    });
  }

  if (toggles) {
    if (playbackFailed) {
      retry();
    } else if (isPlaying || wantsPlayback || reconnecting || bufferingVisible || !audioEl.paused) {
      pause();
    } else {
      localResume();
    }
    return;
  }

  sync?.playIntent();
  await loadAndPlay(song);
}

/** How {@link startQueue} treats the song it starts at. */
export interface StartQueueOptions {
  source?: PlaybackSource | null;
  /**
   * The caller means "carry on with this song" (an album's Play pill on the album's loaded track),
   * so the account's session shown from another device counts as loaded too: it resumes there
   * when that device is live, else is picked up here at its second — not a new listen, and its
   * queue is left as it is.
   */
  resumeIfLoaded?: boolean;
  /**
   * True: play the list in random order, starting at a random song (`index` is ignored); what a
   * Play button asks for when the list's shuffle is on. False: in the list's order. Left out: the
   * source's remembered setting decides, starting at `index` either way (a row tap). Turning
   * shuffle off in Now Playing carries on in the list's order.
   */
  shuffle?: boolean;
}

/**
 * Play `contextQueue` from `index`, and never pause. The queue is always re-seeded (Play from a
 * list makes that list the queue); if the target song is the one already loaded here it keeps
 * playing, or resumes when paused, rather than restarting. This is what every control labelled
 * Play or Shuffle, a row menu's Play, and the phone's row-tap rule call — none of them may toggle.
 *
 * While the account's session is shown from another device (or only remembered), starting a list
 * is a local play intent wherever its first song happens to be: the list becomes the queue and
 * starts here, from the top, and takes the session — a Shuffle that lands on the song the phone is
 * playing included. Only `resumeIfLoaded` resumes the session's
 * song instead.
 */
async function startQueue(contextQueue: PlayerSong[], index = 0, options: StartQueueOptions = {}) {
  if (offlineStore.active) {
    const playable = playableQueue(contextQueue, index);
    contextQueue = playable.queue;
    index = playable.index;
  }
  if (options.shuffle && contextQueue.length > 0) {
    // The random first song is drawn here, so the rest of this function (the session, the
    // already-loaded check) sees the song that will actually play.
    index = Math.floor(Math.random() * contextQueue.length);
  }
  const song = contextQueue[index];
  if (!song) return;

  const remote = remoteView();
  if (options.resumeIfLoaded && remote && remote.song?.id === song.id) {
    miniPlayerDismissed = false; // a play intent brings the bar back, as below
    if (!remote.isPlaying) remote.resume();
    return;
  }
  if (!ensureAudioEl() || !audioEl) return;

  // Starting a list here while the session plays elsewhere takes the session (a local play
  // intent); the paused leftovers of a superseded device are not "already loaded".
  const leftovers = remote !== null;
  // Carrying on with the loaded song keeps its queue: re-seeding would reshuffle a shuffled one
  // and drop what Previous goes back to.
  // By its stream too: a share link's track is not the library song with the same id (as playSong).
  const isLoaded =
    !leftovers && currentSong?.id === song.id && currentSong?.streamUrl === song.streamUrl;
  if (isLoaded) keepLoadedSong();
  const carriesOn = options.resumeIfLoaded && isLoaded;
  if (!carriesOn) seedQueue(song, contextQueue, index, options);
  sync?.playIntent();

  if (isLoaded) {
    // A play intent even when nothing needs to start: after "Hide player", pressing Play on a
    // list that begins with the playing song must bring the bar back. attemptPlay (the other
    // place that clears this) only runs when paused.
    miniPlayerDismissed = false;
    refreshActionHandlers(); // the new queue decides whether Next is live
    if (audioEl.paused) {
      reloadIfGivenUp();
      void attemptPlay();
    } else {
      sync?.changed(); // the new queue is news even though the song plays on
    }
    return;
  }

  await loadAndPlay(song);
}

function skipToRecord(source: SkipSource): SkipPress | null {
  const remote = remoteView();
  if (remote) {
    const song = remote.song;
    if (!remote.heldByReachableDevice || !song || !remote.hasNext || !tracksSkips(song))
      return null;
    return { songId: song.id, positionSeconds: remote.currentTime, source };
  }
  const song = currentSong;
  const neverHeard = pendingPick() !== null;
  const heardToTheEnd = sourceFinished;
  if (!song || neverHeard || heardToTheEnd || !canAdvance() || !tracksSkips(song)) return null;
  return {
    songId: song.id,
    positionSeconds: audioEl?.currentTime ?? currentTime,
    source
  };
}

/** Next, pressed by someone: steers the session where it plays, else a local play intent. */
function playNext(source: SkipSource = 'app') {
  stepForward(skipToRecord(source));
}

/** Leave a song that was just removed from the library: the same step as Next, but no skip. */
function moveOnFromRemovedSong() {
  stepForward(null);
}

function stepForward(skip: SkipPress | null) {
  const remote = remoteView();
  if (remote) {
    if (skip) recordSkip(skip);
    remote.next();
    return;
  }
  if (queueIndex >= 0) sync?.playIntent();
  nextTrack(skip);
}

/** Move one on in the local queue (or let the station supply the next track). */
function nextTrack(skip: SkipPress | null = null) {
  if (queueIndex < 0) return;
  if (queueIndex < queue.length - 1) {
    if (skip) recordSkip(skip);
    advance();
    return;
  }
  if (repeatMode === 'all' && queue.length > 0) {
    if (skip) recordSkip(skip);
    queueIndex = 0;
    void loadAndPlay(queue[0], 'next');
    return;
  }
  // At the tail. This is the path a one-track album takes: nothing follows it in the queue, so the
  // station is what keeps the music going instead of the bar going silent.
  const from = queueIndex;
  const leaving = queue[from]?.id;
  void topUpRadio().then((appended) => {
    // A second Next, or the song ending, while the station was asked has already moved on.
    if (queueIndex !== from || queue[from]?.id !== leaving) return;
    if (appended) {
      if (skip) recordSkip(skip);
      advance();
    } else if (wantsPlayback && canAdvance() && trackRetries < RETRY_DELAYS_MS.length) {
      // The station could not be asked (a redeploy, a dropped connection): ask again inside the
      // window a hidden page has before iOS suspends it, rather than ending on silence.
      if (recoveryTimer !== null) clearTimeout(recoveryTimer);
      recoveryTimer = afterDelay(RETRY_DELAYS_MS[trackRetries++], () => nextTrack());
    } else if (reconnecting) {
      stopTrying();
    }
  });
}

function advance() {
  queueIndex += 1;
  void loadAndPlay(queue[queueIndex], 'next');
  maybePrefetchRadio();
}

/** True while there is either a queued track ahead or a station able to supply one. */
function canAdvance(): boolean {
  if (queueIndex < 0) return false;
  if (repeatMode === 'all' && queue.length > 0) return true;
  return (
    queueIndex < queue.length - 1 ||
    (!offlineStore.active && radioSeedId !== null && !radioExhausted)
  );
}

/** Cycle Repeat Off -> Repeat All -> Repeat One -> Repeat Off for the local queue. */
function cycleRepeat() {
  if (remoteView() || queueIndex < 0) return;
  repeatMode = repeatMode === 'off' ? 'all' : repeatMode === 'all' ? 'one' : 'off';
  cancelCrossfade();
  resetStandbyDeck();
  refreshActionHandlers();
  if (repeatMode === 'off') maybePrefetchRadio();
}

/**
 * Now Playing's Shuffle button. On: what follows the playing song is reordered at random (the song
 * plays on, and what was heard stays behind it for Previous). Off: the list's own order from the
 * playing song on, when this device knows it. Changes the queue on this device only — while the
 * session plays elsewhere there is no command to carry it there, so the button is not offered.
 */
function toggleShuffle() {
  if (remoteView() || queueIndex < 0) return;
  // The songs added by hand keep their place and order either way: only the list behind them
  // shuffles or goes back to its own order.
  const added = queuedSongs(queue, queueIndex, queuedBlock);
  if (shuffleOn) {
    if (unshuffledQueue) {
      const list = clearQueued(queue, queueIndex, queuedBlock).queue;
      // Playing a song added by hand, the list carries on from the last of its own songs played —
      // unless Shuffle went on while that song played, which made it part of the saved order.
      const saved = unshuffledQueue;
      let anchor = queueIndex;
      while (anchor > 0 && addedByHand.has(list[anchor]) && !saved.includes(list[anchor])) {
        anchor -= 1;
      }
      // A list song dragged among the ones added by hand plays there, not a second time after them.
      const rest = saved.filter((s) => s === list[anchor] || !added.includes(s));
      const ordered = unshuffle(list, queueIndex, rest, anchor);
      const edit = enqueue(ordered, queueIndex, NO_QUEUED, added, 'next');
      queue = edit.queue;
      queuedBlock = edit.block;
    }
    shuffleOn = false;
    unshuffledQueue = null;
  } else {
    unshuffledQueue = clearQueued(queue, queueIndex, queuedBlock).queue;
    const live = queuedRange(queueIndex, queuedBlock);
    queue = shuffleUpcoming(queue, added.length > 0 ? live.end - 1 : queueIndex);
    shuffleOn = true;
  }
  if (queueSource?.shuffleScope) shufflePrefs.set(queueSource.shuffleScope, shuffleOn);
  cancelCrossfade();
  resetStandbyDeck();
  applyCurrentGain();
  if (nativeEl && currentSong) nativeEl.setMetadata(nativeTrack(currentSong, queueIndex));
  refreshActionHandlers(); // the device's own upcoming tracks follow the new order
  maybePrefetchRadio();
  sync?.changed(); // "up next" is news to a device that picks the session up
}

/**
 * A list's own Shuffle toggle. Remembers `on` for the list's scope, and when the queue playing here
 * came from that scope, shuffles it or puts it back in order as Now Playing's button would. It
 * never starts anything: Play does, in the state the toggle shows.
 */
function setShuffleFor(scope: ShuffleScope, on: boolean) {
  const playing = !remoteView() && queueIndex >= 0 && queueSource?.shuffleScope === scope;
  if (playing && shuffleOn !== on) toggleShuffle();
  else shufflePrefs.set(scope, on);
}

// ── The queue view ─────────────────────────────────────────────────────────
// Now Playing's Queue lists what follows the current song and edits it; a row's swipe and its
// menu add to it. Every edit is this device's own, like Shuffle: while the session plays on another
// device its queue is that device's, and there is no command to carry an edit there.

/** What adding to the queue did, so the caller can say so. */
export type QueueAddOutcome = 'queued' | 'started' | 'elsewhere' | 'unavailable';

/** Snapshot of a single upcoming track removed from the queue, so Undo can put it back. */
export interface RemovedQueueItem {
  song: PlayerSong;
  position: number;
  wasQueued: boolean;
  unshuffledIndex: number | null;
}

function applyQueueEdit(edit: QueueEdit<PlayerSong>) {
  queue = edit.queue;
  queuedBlock = edit.block;
  cancelCrossfade();
  resetStandbyDeck();
  refreshActionHandlers(); // the device's own upcoming tracks, and whether Next is live
  maybePrefetchRadio();
  sync?.changed(); // "up next" is news to a device that picks the session up
}

/** Whether the queue can be edited here: something is loaded, and it plays on this device. */
function queueEditable(): boolean {
  return remoteView() === null && queueIndex >= 0;
}

/**
 * Add a song to the queue: `last` (Add to queue, a row's swipe) after the songs already added,
 * `next` (Play next) straight after the current song. With nothing loaded there is no queue to
 * add to, so the song simply plays — what someone adding the first song wants to hear next.
 */
function addToQueue(song: PlayerSong, where: 'next' | 'last' = 'last'): QueueAddOutcome {
  if (!canPlay(song)) return 'unavailable';
  if (remoteView()) return 'elsewhere';
  if (queueIndex < 0 || !currentSong) {
    void startQueue([song], 0);
    return 'started';
  }
  const entry = { ...song };
  addedByHand.add(entry);
  applyQueueEdit(enqueue(queue, queueIndex, queuedBlock, [entry], where));
  return 'queued';
}

function addManyToQueue(
  songs: readonly PlayerSong[],
  where: 'next' | 'last' = 'last'
): QueueAddOutcome {
  const playable = songs.filter((song) => canPlay(song));
  if (playable.length === 0) return 'unavailable';
  if (remoteView()) return 'elsewhere';
  if (queueIndex < 0 || !currentSong) {
    void startQueue(playable, 0);
    return 'started';
  }
  const entries = playable.map((song) => {
    const entry = { ...song };
    addedByHand.add(entry);
    return entry;
  });
  applyQueueEdit(enqueue(queue, queueIndex, queuedBlock, entries, where));
  return 'queued';
}

/**
 * Remove the upcoming song at `position` (0 is the one that plays next).
 * Returns a snapshot so the caller can restore it on Undo, or `null` when uneditable/out of range.
 */
function removeFromQueue(position: number): RemovedQueueItem | null {
  if (!queueEditable()) return null;
  const at = queueIndex + 1 + position;
  if (position < 0 || at >= queue.length) return null;
  const removed = queue[at];
  const live = queuedRange(queueIndex, queuedBlock);
  const wasQueued = at >= live.from && at < live.end;
  const unshuffledIndex = unshuffledQueue ? unshuffledQueue.indexOf(removed) : -1;
  // Under Shuffle, the list's own order is what turning it off goes back to: a song taken out of
  // the queue must not come back with it.
  if (unshuffledQueue && unshuffledIndex >= 0) {
    unshuffledQueue = [
      ...unshuffledQueue.slice(0, unshuffledIndex),
      ...unshuffledQueue.slice(unshuffledIndex + 1)
    ];
  }
  applyQueueEdit(removeUpcoming(queue, queueIndex, queuedBlock, position));
  return {
    song: removed,
    position,
    wasQueued,
    unshuffledIndex: unshuffledIndex >= 0 ? unshuffledIndex : null
  };
}

/**
 * Put a single previously removed upcoming song back into the queue.
 * Returns whether the song was restored.
 */
function restoreRemovedFromQueue(snapshot: RemovedQueueItem): boolean {
  if (!queueEditable() || !canPlay(snapshot.song)) return false;
  const entry = snapshot.wasQueued ? { ...snapshot.song } : snapshot.song;
  if (snapshot.wasQueued) addedByHand.add(entry);
  if (unshuffledQueue && snapshot.unshuffledIndex !== null && !unshuffledQueue.includes(entry)) {
    const insertAt = Math.max(0, Math.min(snapshot.unshuffledIndex, unshuffledQueue.length));
    unshuffledQueue = [
      ...unshuffledQueue.slice(0, insertAt),
      entry,
      ...unshuffledQueue.slice(insertAt)
    ];
  }
  applyQueueEdit(
    restoreUpcoming(queue, queueIndex, queuedBlock, entry, snapshot.position, snapshot.wasQueued)
  );
  return true;
}

/** Move the upcoming song at `from` so it plays at `to` (both counted from the next song). */
function moveInQueue(from: number, to: number) {
  if (!queueEditable() || from === to) return;
  applyQueueEdit(moveUpcoming(queue, queueIndex, queuedBlock, from, to));
}

/**
 * Take the songs added by hand back out: what follows is the list again.
 * Returns the cleared songs in order so the caller can restore them on Undo.
 */
function clearAddedToQueue(): PlayerSong[] {
  if (!queueEditable()) return [];
  const cleared = queuedSongs(queue, queueIndex, queuedBlock);
  if (cleared.length === 0) return [];
  applyQueueEdit(clearQueued(queue, queueIndex, queuedBlock));
  return cleared;
}

/**
 * Put previously cleared hand-added songs back at the head of the queue in their original order.
 * Returns whether the songs were restored.
 */
function restoreAddedToQueue(songs: readonly PlayerSong[]): boolean {
  if (!queueEditable() || songs.length === 0) return false;
  const entries = songs.filter(canPlay).map((song) => {
    const entry = { ...song };
    addedByHand.add(entry);
    return entry;
  });
  if (!entries.length) return false;
  applyQueueEdit(enqueue(queue, queueIndex, queuedBlock, entries, 'next'));
  return true;
}

/**
 * Play the upcoming song at `position` now. The ones it jumps over stay behind it, for Previous,
 * as a skip leaves them; the station keeps its seed (this is a step through the queue, not a new
 * pick). A local play intent.
 */
function skipToInQueue(position: number) {
  if (!queueEditable()) return;
  const at = queueIndex + 1 + position;
  if (position < 0 || at >= queue.length) return;
  sync?.playIntent();
  queueIndex = at;
  void loadAndPlay(queue[queueIndex], 'next');
  maybePrefetchRadio();
}

/**
 * Play the wrapped Repeat All song at `position` (0-based within `repeatLoop`) now, without
 * mutating `queuedBlock` or `unshuffledQueue`. A local play intent.
 */
function skipToRepeatLoop(position: number) {
  if (!queueEditable() || repeatMode !== 'all' || queueIndex < 0 || queue.length === 0) return;
  const loopLength = queue.length === 1 ? 1 : queueIndex;
  if (!Number.isInteger(position) || position < 0 || position >= loopLength) return;
  sync?.playIntent();
  queueIndex = position;
  void loadAndPlay(queue[queueIndex], 'next');
}

function librarySongIds(songs: readonly PlayerSong[]): number[] {
  return songs.filter((song) => !isCatalogSong(song)).map((song) => song.id);
}

/**
 * The station ranks library songs, so a catalog pick seeds it from a library song of its list. A
 * list with none has no station and ends at its last track.
 */
function radioSeedFor(song: PlayerSong): number | null {
  if (!isCatalogSong(song)) return song.id;
  return queue.find((entry) => !isCatalogSong(entry))?.id ?? null;
}

/** Fetch the next batch before the queue actually runs out, so no gap is heard. */
function maybePrefetchRadio() {
  if (repeatMode !== 'off') return;
  if (queue.length - 1 - queueIndex <= RADIO_PREFETCH_AT) void topUpRadio();
}

/**
 * Append the station's next tracks to the queue, resolving ids against the rows the library
 * already holds.
 *
 * The ranking itself is deliberately not here: it lives in `RadioRanker` on the server. This end
 * only joins ids and appends.
 *
 * @returns whether anything was appended.
 */
async function topUpRadio(): Promise<boolean> {
  if (offlineStore.active || radioSeedId === null || radioExhausted) return false;
  if (radioTopUp) return radioTopUp;

  const seed = radioSeedId;
  radioTopUp = (async () => {
    try {
      const api = cachedPlayerApi ?? (await loadPlayerApi());
      const songsStore = cachedSongsStore ?? (await loadSongsStore());
      if (offlineStore.active) return false;
      const heard = librarySongIds(queue);
      const ids = await api.fetchRadio(seed, heard.slice(-RADIO_EXCLUDE_CAP), RADIO_BATCH);
      // The user may have picked something else while this was in flight; those ids are for a
      // station nobody is listening to any more.
      if (offlineStore.active || radioSeedId !== seed) return false;

      const queued = new Set(heard);
      const rows = songsStore.songsById;
      const additions: PlayerSong[] = [];
      for (const id of ids) {
        if (queued.has(id)) continue;
        const row = rows.get(id);
        if (!row) continue; // not in this account's library view — skip rather than guess a URL
        additions.push(toPlayerSong(row, artistOfSong(row)));
        queued.add(id);
      }

      if (additions.length === 0) {
        // An empty library view means the rows have not arrived yet (a restored queue can run
        // dry seconds after a reload), not that the station has nothing left — asking again
        // later is right; calling it exhausted would silence it until the next deliberate pick.
        if (rows.size > 0) radioExhausted = true;
        return false;
      }

      queue = [...queue, ...additions];
      refreshActionHandlers(); // a next track exists now, so the OS control lights up
      sync?.changed(); // "up next" moved on; another device picking the session up gets it too
      return true;
    } catch (err) {
      // A failed top-up is not worth a toast: the user asked to play a song, not to run a radio.
      // A refusal ends the station — a song played from a chat share link has no radio, and
      // a Next button that stays lit and does nothing is worse than one that goes out. Picking
      // another track revives it. A request that could not be made or answered (a redeploy, a
      // dropped connection, a proxy timeout) is only this attempt, though: ending the station on
      // one of those is what left a shuffled album silent after a single blip. The next track
      // change, or the retry at the end of the queue, asks again.
      if (isRefusal(err)) radioExhausted = true;
      return false;
    } finally {
      radioTopUp = null;
    }
  })();

  return radioTopUp;
}

/**
 * Previous, the way every player does it: a few seconds into a track it
 * restarts the track, otherwise it goes back one item; on the first item it restarts. Reads the
 * element's exact position rather than the 10 Hz mirror, so a press right at the threshold does
 * what the displayed time says. Restarting keeps the play/pause state.
 */
function playPrevious() {
  const remote = remoteView();
  if (remote) {
    remote.previous();
    return;
  }
  previousTrack(true);
}

/** `intent`: pressed by someone here (a claim when it starts a track), not a remote command. */
function previousTrack(intent: boolean) {
  const position = googleCast.connected
    ? googleCast.currentTime
    : (audioEl?.currentTime ?? currentTime);
  const action = previousAction(position, queueIndex);
  if (action === 'none') return;
  if (action === 'restart') {
    if (googleCast.connected) {
      googleCast.seek(0);
      currentTime = 0;
      lastPlayedPosition = 0;
    } else {
      localSeek(0);
    }
    return;
  }
  if (intent) sync?.playIntent();
  queueIndex -= 1;
  void loadAndPlay(queue[queueIndex], 'previous');
}

function pause() {
  const remote = remoteView();
  if (remote) {
    remote.pause();
    return;
  }
  if (googleCast.connected) {
    googleCast.pause();
    return;
  }
  pauseHere();
}

/** Someone pressed Pause: a pick still in its pre-flight must not start playing after it. */
function pauseHere() {
  dropPendingLoad();
  localPause();
}

function localPause() {
  cancelCrossfade();
  wantsPlayback = false;
  reconnecting = false;
  playbackFailed = false;
  clearRecovery();
  clearBuffering();
  audioEl?.pause();
  isPlaying = false;
}

/**
 * Pause only this device's local audio element when active, without touching `queue`,
 * `queueIndex`, `currentSong`, `currentTime`, persistence, or any remote Connect session.
 */
function pauseLocal() {
  if (
    isPlaying ||
    wantsPlayback ||
    reconnecting ||
    bufferingVisible ||
    (audioEl !== null && !audioEl.paused)
  ) {
    pauseHere();
  }
}

function onLocalPlay(listener: () => void): () => void {
  localPlayListeners.add(listener);
  return () => {
    localPlayListeners.delete(listener);
  };
}

function onVolumeChange(listener: (volume: number) => void): () => void {
  volumeListeners.add(listener);
  return () => {
    volumeListeners.delete(listener);
  };
}

function resume() {
  const remote = remoteView();
  if (remote) {
    remote.resume();
    return;
  }
  if (googleCast.connected) {
    googleCast.play();
    return;
  }
  localResume();
}

function localResume() {
  ensureAudioEl();
  playbackFailed = false;
  reconnecting = false;
  if (currentSong) sync?.playIntent();
  reloadIfGivenUp();
  void attemptPlay();
}

/** Reload the current track from `lastPlayedPosition` after a failure or stall. */
function retry() {
  const remote = remoteView();
  if (remote) {
    remote.resume();
    return;
  }
  const el = ensureAudioEl();
  const song = currentSong;
  if (!el || !song) return;
  playbackFailed = false;
  reconnecting = false;
  clearRecovery();
  clearBuffering();
  trackRetries = 0;
  skipsInARow = 0;
  sourceNeedsReload = false;
  sync?.playIntent();
  reloadSource(el, song);
  void attemptPlay();
}

/**
 * A stream that failed for good cannot be played again as it is: load it afresh, from the second
 * it reached, with its retries back.
 */
function reloadIfGivenUp() {
  const el = audioEl;
  const song = currentSong;
  if (el && song && (sourceNeedsReload || el.error)) {
    clearRecovery(); // this reload replaces any still pending
    trackRetries = 0;
    skipsInARow = 0;
    reloadSource(el, song);
  }
}

function togglePlay() {
  const remote = remoteView();
  if (remote) {
    if (remote.isPlaying) remote.pause();
    else remote.resume();
    return;
  }
  if (googleCast.connected) {
    if (googleCast.isPlaying) googleCast.pause();
    else googleCast.play();
    return;
  }
  if (playbackFailed) {
    retry();
    return;
  }
  if (isPlaying || wantsPlayback || reconnecting || bufferingVisible) pauseHere();
  else localResume();
}

function seek(time: number) {
  const remote = remoteView();
  if (remote) {
    remote.seek(time);
    return;
  }
  if (googleCast.connected) {
    googleCast.seek(time);
    currentTime = time;
    lastPlayedPosition = time;
    return;
  }
  localSeek(time);
}

function localSeek(time: number) {
  cancelCrossfade();
  if (audioEl) {
    audioEl.currentTime = time;
    currentTime = time;
    lastPlayedPosition = time;
    updatePositionState();
    persistPlayback(); // a seek while paused is the one position change the rAF loop never sees
    sync?.changed();
  }
}

function setVolume(vol: number) {
  const clamped = Math.max(0, Math.min(1, vol));
  volumeState = clamped;
  if (clamped > 0) lastNonZeroVolume = clamped;
  if (googleCast.connected) {
    googleCast.setVolume(clamped);
    notifyVolumeChange(clamped);
    return;
  }
  applyCurrentGain();
  notifyVolumeChange(clamped);
}

function setPlaybackRate(rate: number) {
  const clamped = Math.max(0.25, Math.min(2, rate));
  playbackRateState = clamped;
  if (audioEl) {
    audioEl.defaultPlaybackRate = clamped;
    audioEl.playbackRate = clamped;
  }
  if (standbyAudioEl) {
    standbyAudioEl.defaultPlaybackRate = clamped;
    standbyAudioEl.playbackRate = clamped;
  }
  if (activeCrossfade) {
    activeCrossfade.outgoingEl.defaultPlaybackRate = clamped;
    activeCrossfade.outgoingEl.playbackRate = clamped;
  }
  updatePositionState();
  sync?.changed(); // other devices extrapolate the position at this rate
}

function clearSleepTimerHandles() {
  if (sleepTimerTimeout !== null) clearTimeout(sleepTimerTimeout);
  if (sleepTimerInterval !== null) clearInterval(sleepTimerInterval);
  sleepTimerTimeout = null;
  sleepTimerInterval = null;
}

function nativeSleepTimerPayload(): NativeSleepTimer {
  if (sleepTimerMode === 'duration' && sleepTimerEndsAt !== null) {
    return { mode: 'duration', endsAtMs: sleepTimerEndsAt };
  }
  if (sleepTimerMode === 'end_of_track') {
    return { mode: 'end_of_track' };
  }
  return { mode: 'off' };
}

function syncNativeSleepTimer() {
  nativeEl?.setSleepTimer(nativeSleepTimerPayload());
}

function updateSleepTimerRemaining() {
  if (sleepTimerMode !== 'duration' || sleepTimerEndsAt === null) return;
  const remainingMs = sleepTimerEndsAt - Date.now();
  if (remainingMs <= 0) {
    fireSleepTimer();
    return;
  }
  sleepTimerRemainingSeconds = Math.ceil(remainingMs / 1000);
}

function fireSleepTimer() {
  cancelSleepTimer();
  pauseLocal();
}

function scheduleSleepTimerDeadline(endsAtMs: number) {
  clearSleepTimerHandles();
  const remainingMs = endsAtMs - Date.now();
  if (remainingMs <= 0) {
    cancelSleepTimer();
    return;
  }
  sleepTimerMode = 'duration';
  sleepTimerEndsAt = endsAtMs;
  sleepTimerRemainingSeconds = Math.ceil(remainingMs / 1000);
  sleepTimerTimeout = setTimeout(() => {
    fireSleepTimer();
  }, remainingMs);
  // eslint-disable-next-line local/no-bare-poll -- local sleep timer countdown clock, not a server poll
  sleepTimerInterval = setInterval(() => {
    updateSleepTimerRemaining();
  }, 1000);
  syncNativeSleepTimer();
}

function setSleepTimer(minutes: number) {
  if (remoteView() !== null) return;
  if (!Number.isFinite(minutes) || minutes <= 0) {
    cancelSleepTimer();
    return;
  }
  scheduleSleepTimerDeadline(Date.now() + Math.round(minutes * 60_000));
}

function adjustSleepTimer(deltaMinutes: number) {
  if (remoteView() !== null) return;
  if (!Number.isFinite(deltaMinutes) || deltaMinutes === 0) return;
  if (sleepTimerMode === 'duration' && sleepTimerEndsAt !== null) {
    const nextEndsAt = sleepTimerEndsAt + Math.round(deltaMinutes * 60_000);
    if (nextEndsAt <= Date.now()) {
      return;
    }
    scheduleSleepTimerDeadline(nextEndsAt);
    return;
  }
  if (deltaMinutes > 0) {
    setSleepTimer(deltaMinutes);
  }
}

function setSleepTimerEndOfTrack() {
  if (remoteView() !== null) return;
  clearSleepTimerHandles();
  sleepTimerMode = 'end_of_track';
  sleepTimerEndsAt = null;
  sleepTimerRemainingSeconds = 0;
  syncNativeSleepTimer();
}

function cancelSleepTimer() {
  clearSleepTimerHandles();
  sleepTimerMode = 'off';
  sleepTimerEndsAt = null;
  sleepTimerRemainingSeconds = 0;
  syncNativeSleepTimer();
}

/** Open Safari's AirPlay route picker for the audio element (no-op where it does not exist). */
function showAirPlayPicker() {
  if (nativeEl) {
    nativeEl.showRoutePicker();
    return;
  }
  const el = audioEl as (HTMLAudioElement & { webkitShowPlaybackTargetPicker?: () => void }) | null;
  el?.webkitShowPlaybackTargetPicker?.();
}

function initGoogleCast() {
  if (!browser || nativeEl) return;
  googleCast.init({
    onConnected: () => {
      const song = currentSong;
      const resumePlaying = isPlaying || wantsPlayback;
      const position = audioEl?.currentTime ?? currentTime;
      if (audioEl) {
        cancelCrossfade();
        audioEl.pause();
        stopRaf();
      }
      isPlaying = false;
      wantsPlayback = false;
      if (song) {
        void loadCurrentSongOnCast(song, position, resumePlaying);
      }
    },
    onDisconnected: (lastPositionSeconds) => {
      currentTime = lastPositionSeconds;
      lastPlayedPosition = lastPositionSeconds;
      if (audioEl && currentSong) {
        try {
          audioEl.currentTime = lastPositionSeconds;
        } catch {
          // Audio element may not have metadata loaded yet.
        }
      }
    },
    onTrackEnded: () => {
      if (repeatMode === 'one' && currentSong) {
        void loadCurrentSongOnCast(currentSong, 0, true);
        return;
      }
      if (canAdvance()) {
        playNext('app');
      }
    }
  });
}

async function loadCurrentSongOnCast(
  song: PlayerSong,
  positionSeconds: number,
  autoplay: boolean
): Promise<boolean> {
  return googleCast.loadTrack(
    {
      id: song.id,
      title: song.title,
      artist: song.artist ?? '',
      album: song.album ?? ''
    },
    positionSeconds,
    autoplay
  );
}

/**
 * Opens the Google Cast receiver chooser on desktop Chromium, or the Android MediaRouter Cast
 * sheet inside the Android native shell.
 */
async function startCasting(): Promise<boolean> {
  if (nativeEl?.routePickerKind === 'cast') {
    nativeEl.showRoutePicker();
    return true;
  }
  initGoogleCast();
  return googleCast.requestSession();
}

/**
 * Ends the active Google Cast session cleanly and resumes local playback at the last reported
 * Cast timestamp.
 */
function stopCasting(): void {
  if (!googleCast.connected) return;
  const wasPlayingOnCast = googleCast.isPlaying;
  const resumeAt = googleCast.stopCasting();
  const el = ensureAudioEl();
  const song = currentSong;
  currentTime = resumeAt;
  lastPlayedPosition = resumeAt;
  if (!el || !song) return;
  if (!el.src) {
    loadSource(el, song);
  }
  try {
    el.currentTime = resumeAt;
  } catch {
    // Will seek once metadata is ready via lastPlayedPosition.
  }
  if (wasPlayingOnCast) {
    void attemptPlay();
  }
}

/** Mute, or restore the pre-mute level (falling back to 0.8 if muted from 0). */
function toggleMute() {
  if (googleCast.connected) {
    googleCast.toggleMute();
    return;
  }
  if (volumeState > 0) setVolume(0);
  else setVolume(lastNonZeroVolume > 0 ? lastNonZeroVolume : 0.8);
}

/**
 * Dismiss the MiniPlayer bar: hide the chrome only. Playback is untouched —
 * Media Session is already fully wired (see `refreshActionHandlers`), so lock
 * screen / Control Center controls keep working with the bar out of the way.
 * `attemptPlay()` clears the flag again on the next play intent (a new track,
 * resume, queue advance), which is how the bar comes back. This is what the
 * bar's close (X) affordance calls — it must never destroy state.
 */
function dismissMiniPlayer() {
  miniPlayerDismissed = true;
}

/**
 * Restore a dismissed MiniPlayer bar without disturbing playback, queue position,
 * Media Session state, or cross-device sync.
 */
function restoreMiniPlayer() {
  miniPlayerDismissed = false;
}

function stop() {
  supersedeLoad(); // a pick in its pre-flight, or a reload's gated resume, must not land after this
  stopCrossfade(false);
  resetStandbyDeck();
  if (audioEl) {
    audioEl.pause();
    // Detach the source without assigning '' (an empty string resolves to the
    // page URL and fires a spurious `error` event / "Playback failed" toast).
    audioEl.removeAttribute('src');
    audioEl.load();
  }
  currentSong = null;
  isPlaying = false;
  wantsPlayback = false;
  reconnecting = false;
  playbackFailed = false;
  clearRecovery();
  clearBuffering();
  cancelSleepTimer();
  sourceIsConverted = false;
  suspectedFormat = null;
  sourceNeedsReload = false;
  skipsInARow = 0;
  currentTime = 0;
  duration = 0;
  queue = [];
  queueSource = null;
  queueIndex = -1;
  queuedBlock = NO_QUEUED;
  shuffleOn = false;
  repeatMode = 'off';
  unshuffledQueue = null;
  radioSeedId = null;
  radioExhausted = false;
  miniPlayerDismissed = false;
  const ms = mediaSession();
  if (ms) {
    ms.metadata = null;
    ms.playbackState = 'none';
  }
}

/**
 * Mark the in-page/global detail panel as mounted so the MiniPlayer hides while
 * it's open. Callers register from an `$effect` (SongDetailHost), so the
 * increment/decrement are `untrack`ed: `panelMountedCount += 1` reads the state,
 * and without untrack that read becomes a dependency of the caller's effect —
 * the subsequent write then re-fires it forever (effect_update_depth_exceeded).
 * Untracking the read keeps writes notifying subscribers (the MiniPlayer) while
 * making this safe to call from any reactive context.
 */
function registerPanel(): () => void {
  untrack(() => (panelMountedCount += 1));
  return () => {
    untrack(() => (panelMountedCount = Math.max(0, panelMountedCount - 1)));
  };
}

// ── Surviving a reload ─────────────────────────────────────────────────────
// A reload destroys the document and the audio element with it, so the store
// keeps a per-tab snapshot (queue, index, position, volume, playing) in
// sessionStorage and puts it back on boot. Two writers: a Svelte effect that
// fires on any change to the state the snapshot carries (a new song, a queue
// top-up, pause, volume, dismiss, stop) and a position writer — the rAF loop
// every few seconds plus the unload hook for the exact second a reload hits.
// Position is deliberately NOT tracked by the effect: `currentTime` commits at
// ~10 Hz while playing, and nothing needs it stored that often.
//
// The queue is an entry of its own (see $lib/player-snapshot), written only
// when the queue is a different array. It can be the whole library, and storing
// that holds the main thread for a tenth of a second on a phone; everything
// else is a small entry, which is all a position write, a pause or a volume
// change costs.

/** The account the snapshot is written for; null until the app layout opts in. */
let persistUserId: string | null = null;
let persistenceStarted = false;

function playbackStorage(): Storage | null {
  if (!browser) return null;
  try {
    return window.sessionStorage;
  } catch {
    return null; // storage access itself can throw under strict privacy settings
  }
}

let snapshots: PlaybackSnapshotStore | null = null;

/** The snapshot's entries in this tab's storage, and the memory of which queue they hold. */
function snapshotStore(): PlaybackSnapshotStore {
  return (snapshots ??= createPlaybackSnapshotStore(playbackStorage()));
}

/**
 * Compose the snapshot from live state. Reads the reactive fields directly so
 * the persistence effect below tracks exactly the set it should; the position
 * comes off the element (a plain DOM read) rather than the reactive mirror.
 */
function composePlaybackSnapshot(): PlaybackSnapshot | null {
  if (!persistUserId || !currentSong || queueIndex < 0) return null;
  return {
    userId: persistUserId,
    queue,
    ...(queueSource ? { source: queueSource } : {}),
    queueIndex,
    position: audioEl?.currentTime ?? 0,
    wasPlaying: isPlaying,
    volume: volumeState,
    radioSeedId,
    radioExhausted,
    shuffle: shuffleOn,
    repeat: repeatMode,
    miniPlayerDismissed,
    savedAt: Date.now(),
    ...(queuedCount(queueIndex, queuedBlock) > 0
      ? { queued: queuedRange(queueIndex, queuedBlock) }
      : {})
  };
}

/**
 * How long a changed snapshot waits before it is written. The change that causes it is usually a
 * tap on Play, and the write must not sit between that tap and `play()`. Changes inside the window
 * coalesce.
 */
const PERSIST_DELAY_MS = 400;
let persistTimer: ReturnType<typeof setTimeout> | null = null;

function schedulePersist() {
  if (persistTimer) return;
  persistTimer = setTimeout(() => {
    persistTimer = null;
    persistPlayback();
  }, PERSIST_DELAY_MS);
}

/** How long a changed queue waits for the main thread to be idle before it is written anyway. */
const QUEUE_WRITE_IDLE_TIMEOUT_MS = 2000;
/** How long it waits where the browser has no idle callback to offer (Safari). */
const QUEUE_WRITE_FALLBACK_MS = 1000;
/** Calls off the queue write that is waiting for its moment, when one is. */
let cancelQueueWrite: (() => void) | null = null;

/**
 * Write a changed queue at the next idle moment. Serialising a long queue and handing it to
 * sessionStorage is synchronous, about 100 ms on a phone for 10,000 songs, and a queue changes
 * because of a tap: the write is kept clear of the tap, the load it starts and the scroll after it.
 */
function scheduleQueueWrite() {
  if (cancelQueueWrite) return;
  const write = () => {
    cancelQueueWrite = null;
    // Something changed again in the meantime: its own delay brings the write back here.
    if (!persistTimer) persistPlayback(true);
  };
  if (typeof requestIdleCallback === 'function') {
    const handle = requestIdleCallback(write, {
      timeout: QUEUE_WRITE_IDLE_TIMEOUT_MS
    });
    cancelQueueWrite = () => cancelIdleCallback(handle);
  } else {
    const handle = setTimeout(write, QUEUE_WRITE_FALLBACK_MS);
    cancelQueueWrite = () => clearTimeout(handle);
  }
}

/**
 * Write the snapshot (or clear it when nothing is loaded). No-op until persistence is on.
 *
 * While the queue is the one already stored, that is the small entry, written here and now. A
 * queue that is not is written with it only when `queueToo` says so (the page is going away) or
 * the page is hidden, where nobody is kept waiting and an idle moment may never be offered.
 * Otherwise the queue waits for one (`scheduleQueueWrite`) and the small entry waits with it: the
 * two are only ever stored together, so until then a reload finds the queue and the song it had
 * before.
 */
function persistPlayback(queueToo = false) {
  if (!persistUserId) return;
  const snapshot = untrack(composePlaybackSnapshot);
  const store = snapshotStore();
  if (
    snapshot &&
    !queueToo &&
    !document.hidden &&
    store.needsQueueWrite(snapshot.queue, snapshot.queueIndex)
  ) {
    // Still inside the delay after a change: that delay comes back here, so leave it to it.
    if (!persistTimer) scheduleQueueWrite();
    return;
  }
  if (persistTimer) {
    clearTimeout(persistTimer);
    persistTimer = null;
  }
  cancelQueueWrite?.();
  cancelQueueWrite = null;
  store.write(snapshot);
}

function startPersistence() {
  if (persistenceStarted || !browser) return;
  persistenceStarted = true;

  $effect.root(() => {
    $effect(() => {
      composePlaybackSnapshot(); // tracked reads: this is what a later write depends on
      untrack(schedulePersist);
    });
  });

  // `pagehide` is the reload/close moment; `visibilitychange` covers mobile
  // browsers that discard a background tab without ever firing it. Either may
  // be the last script this document runs, so a queue still waiting is written.
  window.addEventListener('pagehide', () => persistPlayback(true));
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden') persistPlayback(true);
  });
}

/**
 * Put a snapshot written by this account back onto the store and, when the
 * browser allows a fresh document to start audio, resume where it stopped.
 * Live state wins: a song already loaded (played from a chat share link, still
 * playing after a soft navigation into the app) is never replaced by a stored one.
 */
function restorePlayback(userId: string) {
  const store = snapshotStore();
  const snapshot = store.read();
  if (!snapshot) return;
  if (snapshot.userId !== userId) {
    store.write(null); // another account's queue — never inherit it
    return;
  }
  if (untrack(() => currentSong) !== null) return;
  const el = ensureAudioEl();
  if (!el) return;

  const playable = playableQueue(snapshot.queue, snapshot.queueIndex, snapshot.queued);
  const song = playable.queue[playable.index];
  if (!song) return;
  const position = song === snapshot.queue[snapshot.queueIndex] ? snapshot.position : 0;
  queue = playable.queue;
  queueSource = snapshot.source ?? null;
  queueIndex = playable.index;
  queuedBlock = playable.block;
  for (const entry of queuedSongs(queue, queueIndex, queuedBlock)) addedByHand.add(entry);
  radioSeedId = snapshot.radioSeedId;
  radioExhausted = snapshot.radioExhausted;
  // The list's own order is not kept across a reload: shuffle stays on, and off keeps this order.
  shuffleOn = snapshot.shuffle;
  repeatMode = snapshot.repeat;
  unshuffledQueue = null;
  miniPlayerDismissed = snapshot.miniPlayerDismissed;
  setVolume(snapshot.volume);

  supersedeLoad(); // supersede any play that was somehow already in flight
  currentSong = song;
  currentTime = position;
  duration = 0;
  updateMediaMetadata(song);
  refreshActionHandlers();
  const autoResume = canAutoResume(snapshot, Date.now());
  // Wanted once it may start: with the session plugged in, only after the gate below agrees — a
  // stream recovery must not start what the gate is about to keep silent.
  wantsPlayback = autoResume && !sync;
  loadSource(el, song);
  // Before metadata arrives this sets the default playback start position, which the element
  // seeks to as soon as it can — so the paused bar shows the right second and a later play
  // starts there, without waiting on `loadedmetadata` ourselves.
  el.currentTime = position;
  lastPlayedPosition = position;
  // No `reportPlay` here: coming back to a track is not another listen of it.

  if (!autoResume) return;
  const generation = loadGeneration;
  const resumeRestored = () => {
    // Something else was picked (or picked up) while the gate below was open; that wins.
    if (generation !== loadGeneration || !el.paused) return;
    wantsPlayback = true;
    claimPlaybackAudioSession();
    sync?.playIntent();

    void el
      .play()
      .then(() => (isPlaying = true))
      .catch((err: unknown) => {
        isPlaying = false;
        if (err instanceof DOMException && err.name === 'NotAllowedError') {
          sync?.changed();
          // The browser wants a click before a fresh document may make sound; the toast's
          // action is exactly that click, so playback continues from the same second.
          toast('Playback paused by the reload', {
            description: 'Your browser needs a click before audio can continue.',
            action: { label: 'Resume', onClick: () => resume() }
          });
        }
      });
  };
  // With the account's session plugged in, a reload only carries on by itself when this tab
  // still holds the session or nothing is live elsewhere — music restarting here while it plays
  // on the phone would be the one thing worse than silence. The gate answers within a few seconds.
  if (sync) void sync.restoreGate().then((ok) => ok && resumeRestored());
  else resumeRestored();
}

/** What {@link localPlayback.adopt} starts: another device's session, resolved here. */
export interface AdoptTarget {
  queue: PlayerSong[];
  index: number;
  positionSec: number;
  radioSeedId: number | null;
  /** The session's queue is in shuffled order (its list order is not known here). */
  shuffle?: boolean;
  /**
   * The start is a new listen: Next or Previous onto another song, which starts it from 0:00.
   * Picking the session up at its own song carries on a listen already counted.
   */
  listen?: boolean;
}

/**
 * Pick the account's session up on this device: its queue, positioned at its song and second,
 * playing. The same shape as the reload restore — src, load, the start position, then `play()`
 * with nothing awaited in between, so a tap's user activation (and, on iOS, the background audio
 * session) reaches the element. Not a new listen of the track (no `reportPlay`) unless `listen`
 * says it starts another one, and the station carries on from the session's own seed. Resolves
 * with how `play()` went.
 */
function adoptQueue(target: AdoptTarget): Promise<PlayOutcome> {
  const el = ensureAudioEl();
  const song = target.queue[target.index];
  if (!el || !song || !canPlay(song)) return Promise.resolve('failed');

  cancelCrossfade();
  resetStandbyDeck();
  const playable = playableQueue(target.queue, target.index);
  queue = playable.queue;
  queueSource = null;
  queueIndex = playable.index;
  // The session carries the queue's order, not which songs were added by hand.
  queuedBlock = NO_QUEUED;
  // A session without a station (an older client) still should not end in silence here.
  radioSeedId = target.radioSeedId ?? song.id;
  radioExhausted = false;
  shuffleOn = target.shuffle === true;
  unshuffledQueue = null;

  supersedeLoad(); // a pick still in its pre-flight must not land over this
  currentSong = song;
  currentTime = target.positionSec;
  duration = 0;
  updateMediaMetadata(song);
  refreshActionHandlers();
  loadSource(el, song);
  // As in the reload restore: the start position before metadata, and where the loop (see
  // `songFinished`) measures from.
  el.currentTime = target.positionSec;
  lastPlayedPosition = target.positionSec;
  const played = attemptPlay({ quietBlock: true });
  if (target.listen) reportPlay(song);
  maybePrefetchRadio();
  return played;
}

/**
 * Stand-ins become their rows once the library's rows are here: a session picked up before they
 * arrived keeps every id of its queue (the claim must not cut the account's queue short), under a
 * bare stand-in. One the library turns out not to hold leaves the queue — unless it is the song on
 * the element, which plays on as it is.
 */
function hydrateStandIns(rows: ReadonlyMap<number, ApiSong>) {
  untrack(() => {
    if (rows.size === 0 || !(currentSong?.standIn || queue.some((s) => s.standIn))) return;
    const next: PlayerSong[] = [];
    let index = queueIndex;
    queue.forEach((item, i) => {
      const row = item.standIn ? rows.get(item.id) : undefined;
      if (!item.standIn) next.push(item);
      else if (row) next.push(toPlayerSong(row, artistOfSong(row)));
      else if (i === queueIndex) next.push(item);
      else if (i < queueIndex) index -= 1;
    });
    // Only the song on the element can stay a stand-in; that alone is no news to report.
    if (next.some((song, i) => song !== queue[i]) || next.length !== queue.length) {
      queue = next;
      queueIndex = index;
      queuedBlock = NO_QUEUED;
      resetStandbyDeck();
      refreshActionHandlers();
      sync?.changed(); // "up next" is what this library holds now
    }
    const loaded = currentSong?.standIn ? rows.get(currentSong.id) : undefined;
    if (loaded) {
      currentSong = toPlayerSong(loaded, artistOfSong(loaded));
      updateMediaMetadata(currentSong);
      applyCurrentGain();
    }
  });
}

/**
 * Songs of the queue that stream from the catalog become the library's own copy once there is one.
 * The song on the element plays on as it is: a new source would interrupt it. It is not always the
 * queue's place, which moves ahead while a pick is looked up and comes back when that is dropped.
 */
function adoptArrived(libraryCopyOf: (song: CatalogEntry) => ApiSong | undefined) {
  untrack(() => {
    const own = new Map<PlayerSong, PlayerSong>();
    const swap = (item: PlayerSong): PlayerSong => {
      if (!isCatalogSong(item)) return item;
      const done = own.get(item);
      if (done) return done;
      const row = libraryCopyOf(item);
      if (!row) return item;
      const copy = toPlayerSong(row, artistOfSong(row));
      if (addedByHand.has(item)) addedByHand.add(copy);
      own.set(item, copy);
      return copy;
    };
    const pick = queue[queueIndex];
    const playing = currentSong;
    const playingAt = playing ? songIndexNear(queue, playing.id, queueIndex) : -1;
    const next = queue.map((item, at) =>
      at === queueIndex || at === playingAt ? item : swap(item)
    );
    if (own.size === 0) return;
    queue = next;
    // Its places are not the queue's, so every entry of those two songs waits here.
    if (unshuffledQueue)
      unshuffledQueue = unshuffledQueue.map((item) =>
        item.id === pick?.id || item.id === playing?.id ? item : swap(item)
      );
    resetStandbyDeck();
    refreshActionHandlers();
    sync?.changed();
  });
}

/** This device's own playback, as a report to the session describes it. */
export interface LocalPlaybackState {
  /**
   * The song on the element — or, while a pick is in its pre-flight, the queue's item, which
   * leads the element until it gets there.
   */
  song: PlayerSong;
  /** The queue's library songs: catalog tracks are this device's own, and in nobody's session. */
  queue: number[];
  queueIndex: number;
  positionMs: number;
  durationMs: number | null;
  /** Asked to play: true from the `play()` call on, not only once audio flows. */
  isPlaying: boolean;
  /** The current item is still in its pre-flight: not on the element yet, about to play. */
  loading: boolean;
  playbackRate: number;
  radioSeedId: number | null;
  shuffle: boolean;
}

function localState(): LocalPlaybackState | null {
  return untrack(() => {
    if (queueIndex < 0) return null;
    const item = queue[queueIndex];
    // The queue moves to a pick before its pre-flight: while that is on its way, the pick is what
    // this device is about to play. Otherwise the element's own song is the truth — a pick whose
    // pre-flight failed (or was dropped) leaves the queue on a song that never loaded.
    const loading = pendingPick() !== null;
    const song = loading || !currentSong ? item : currentSong;
    if (!song) return null;
    let ids: number[];
    let index: number;
    if (song.id !== item?.id) {
      const actualAt = isCatalogSong(song) ? -1 : songIndexNear(queue, song.id, queueIndex, true);
      if (actualAt >= 0) {
        ({ ids, index } = localLibraryQueueIds(queue, actualAt));
      } else {
        ids = librarySongIds([song]);
        index = 0;
      }
    } else {
      ({ ids, index } = localLibraryQueueIds(queue, queueIndex));
    }
    // Until the new track is on the element, its position is 0 and its length unknown.
    const loaded = !loading && currentSong?.id === song.id;
    const position = loaded ? (audioEl?.currentTime ?? currentTime) : 0;
    return {
      song,
      queue: ids,
      queueIndex: index,
      positionMs: Math.round(Math.max(0, position) * 1000),
      durationMs:
        loaded && Number.isFinite(duration) && duration > 0 ? Math.round(duration * 1000) : null,
      isPlaying: elementPlaying(),
      loading,
      playbackRate: playbackRateState,
      radioSeedId,
      shuffle: shuffleOn
    };
  });
}

/**
 * Collect library song ids around `at` for Connect state reports. Queues within {@link QUEUE_CAP}
 * are scanned in one pass without intermediate copies; longer queues (e.g. a 30k-track library)
 * only inspect the bounded window that `trimQueue` keeps, avoiding full-library allocations on
 * every state change and 20s heartbeat.
 */
function localLibraryQueueIds(
  songs: readonly PlayerSong[],
  at: number
): { ids: number[]; index: number } {
  if (songs.length <= QUEUE_CAP) {
    const ids: number[] = [];
    let index = 0;
    for (let i = 0; i < songs.length; i++) {
      if (i === at) index = ids.length;
      if (!isCatalogSong(songs[i])) ids.push(songs[i].id);
    }
    if (at >= songs.length) index = ids.length;
    return { ids, index };
  }

  const behind: number[] = [];
  for (
    let i = Math.min(at - 1, songs.length - 1);
    i >= 0 && behind.length < QUEUE_KEEP_BEHIND;
    i--
  ) {
    if (!isCatalogSong(songs[i])) behind.push(songs[i].id);
  }
  behind.reverse();
  const ids = behind;
  const index = ids.length;
  for (let i = Math.max(0, at); i < songs.length && ids.length < QUEUE_CAP; i++) {
    if (!isCatalogSong(songs[i])) ids.push(songs[i].id);
  }
  return { ids, index };
}

/** Where song `id` sits in `songs`: the nearest occurrence at or before `from`, else the first after it. */
function songIndexNear(
  songs: readonly PlayerSong[],
  id: number,
  from: number,
  libraryOnly = false
): number {
  for (let i = Math.min(from, songs.length - 1); i >= 0; i--) {
    if ((!libraryOnly || !isCatalogSong(songs[i])) && songs[i].id === id) return i;
  }
  for (let i = Math.max(0, from + 1); i < songs.length; i++) {
    if ((!libraryOnly || !isCatalogSong(songs[i])) && songs[i].id === id) return i;
  }
  return -1;
}

/**
 * The local element itself, whatever the session is doing — for the playback-sync store only. It
 * reports from here, carries out the commands another device sends, steps aside when superseded
 * and picks a session up. Nothing here is a play intent: the store decides when to claim.
 */
export const localPlayback = {
  /** The song on this device's element (not the session's). */
  get song() {
    return currentSong;
  },
  /** The reactive playing flag (follows the element's events). */
  get isPlaying() {
    return isPlaying;
  },
  /** Playing, or asked to — read straight off the element, so not reactive. */
  playing: elementPlaying,
  /**
   * A pick still in its pre-flight: about to play here, though the element is not on it yet (and
   * after an `ended`, is paused). Not reactive.
   */
  loading: (): PlayerSong | null => untrack(pendingPick),
  state: localState,
  /**
   * Pause for the session's sake: another device took it, or sent Pause. A pick still in its
   * pre-flight is dropped too — nothing else would stop it starting once the pre-flight answers,
   * and this device would play beside the one that now holds the session. (After the song before
   * it ended, the pick waits on the element, paused at 0:00: see `dropPendingLoad`.)
   */
  pause(): void {
    pauseHere();
  },
  /** Resolves with how `play()` went; an autoplay refusal is left to the caller to explain. */
  resume(): Promise<PlayOutcome> {
    if (!ensureAudioEl() || !currentSong) return Promise.resolve('failed');
    return attemptPlay({ quietBlock: true });
  },
  next: () => nextTrack(),
  previous: () => previousTrack(false),
  seek: localSeek,
  adopt: adoptQueue,
  /** The library's rows arrived (or changed): stand-ins from a pick-up become their rows. */
  hydrate: hydrateStandIns,
  /** The library changed: catalog songs of the queue it has now play from it. */
  adoptArrived,
  hasCatalogUpNext: (): boolean =>
    queue.some((song, index) => index !== queueIndex && isCatalogSong(song)),
  /** Close enough to the end that what follows is about to be loaded. */
  endsSoon: (): boolean => endsSoon,
  /** The session just moved to another device: show it, even if the bar was hidden. */
  revealMiniPlayer(): void {
    miniPlayerDismissed = false;
  }
};

let qualityUnsubscribe: (() => void) | null = null;

function ensureQualitySubscription(): void {
  if (!browser || qualityUnsubscribe) return;
  playbackQualityStore.init();
  qualityUnsubscribe = playbackQualityStore.subscribe(() => {
    transcodeFallbackWarned = false;
    resetStandbyDeck();
    syncNativeQueue();
  });
}

/**
 * Warm up the store-owned audio element for the session. Safe to call multiple
 * times and on the server (no-op until `browser`). Call once from the app
 * layout so listeners are wired even before the first play.
 *
 * Passing the signed-in account's id turns on the reload snapshot for that
 * account: the last one is restored (if it was written by the same account)
 * and every change from here on is written back.
 */
export function initPlayer(userId?: string): void {
  void loadPlayerApi();
  void loadSongsStore();
  ensureAudioEl();
  if (!userId || !browser || persistUserId === userId) return;
  persistUserId = userId;
  shufflePrefs.init(userId);
  restorePlayback(userId);
  startPersistence();
}

// The song, state and position getters (and the transport above) follow the account's session
// while it plays elsewhere — see PlayerRemote. Volume, speed and the panel/bar flags stay local.
export const playerStore = {
  /** Where to download `song` from: the original, or decoded where this device cannot play that. */
  sourceFor(song: PlayerSong): { url: string; converted: boolean } {
    ensureAudioEl(); // what can be played is the player's to say, so there has to be one
    return originalSourceFor(song);
  },
  /** How to tell which songs the device keeps. */
  setDownloadedCheck(check: (songId: number) => boolean): void {
    isDownloaded = check;
  },
  /** Songs were downloaded or removed, which changes where capped playback gets them from. */
  downloadsChanged(): void {
    if (playbackQualityStore.activeQuality !== 'original') syncNativeQueue();
  },
  get playbackSource(): PlaybackSource | null {
    if (remoteView() || !currentSong || queue[queueIndex]?.id !== currentSong.id) return null;
    return queueSource;
  },
  get currentSong() {
    const remote = remoteView();
    return remote ? remote.song : currentSong;
  },
  get isPlaying() {
    const remote = remoteView();
    if (remote) return remote.isPlaying;
    if (googleCast.connected) return googleCast.isPlaying;
    return isPlaying;
  },
  get playbackStatus(): PlaybackStatus {
    return currentPlaybackStatus();
  },
  get currentTime() {
    const remote = remoteView();
    if (remote) return remote.currentTime;
    if (googleCast.connected) return googleCast.currentTime;
    return currentTime;
  },
  get duration() {
    const remote = remoteView();
    if (remote) return remote.duration;
    if (googleCast.connected && googleCast.duration > 0) return googleCast.duration;
    return duration;
  },
  get volume() {
    return googleCast.connected ? googleCast.volume : volumeState;
  },
  get playbackRate() {
    return playbackRateState;
  },
  /**
   * Whether the speed controls change what is heard: not while the player shows the account's
   * session from another device — the speed is this device's own, and the session has no command
   * to set it there — so they step out of the way, as the volume does.
   */
  get speedAdjustable() {
    return remoteView() === null;
  },
  get sleepTimerMode(): SleepTimerMode {
    return remoteView() ? 'off' : sleepTimerMode;
  },
  get sleepTimerEndsAt(): number | null {
    return remoteView() ? null : sleepTimerEndsAt;
  },
  get sleepTimerRemainingSeconds(): number {
    return remoteView() ? 0 : sleepTimerRemainingSeconds;
  },
  /**
   * Whether the sleep timer controls act on what is heard: local-device-only, hidden while the
   * player shows the account's session from another device.
   */
  get sleepTimerAvailable(): boolean {
    return remoteView() === null;
  },
  get trackStep(): TrackStep {
    if (remoteView() || !arrival || arrival.song !== currentSong) return 'swap';
    return arrival.step;
  },
  /**
   * The pick this device is still asking the server about (see `loadAndPlay`), which the song and
   * state getters do not show yet.
   */
  get loadingSong(): PlayerSong | null {
    return remoteView() ? null : pendingPick();
  },
  get hasNext() {
    const remote = remoteView();
    return remote ? remote.hasNext : canAdvance();
  },
  /** True whenever a track is loaded: Previous restarts the first item rather than going dark. */
  get hasPrevious() {
    const remote = remoteView();
    if (remote) return remote.song !== null;
    return currentSong !== null && queueIndex >= 0;
  },
  /**
   * Artwork for a step through the local queue, without copying the whole upcoming list.
   * There is no adjacent cover for a restart, a radio pick still to come or a remote session.
   */
  previewStep(step: 'next' | 'previous'): PlayerSong | null {
    if (!queueEditable()) return null;
    if (step === 'next') {
      return queue[queueIndex + 1] ?? (repeatMode === 'all' ? (queue[0] ?? null) : null);
    }
    return previousAction(audioEl?.currentTime ?? currentTime, queueIndex) === 'previous'
      ? queue[queueIndex - 1]
      : null;
  },
  /** Now Playing's Shuffle button is lit. Off while the session plays elsewhere (see below). */
  get shuffle() {
    return remoteView() ? false : shuffleOn;
  },
  /**
   * Whether Shuffle can be pressed: a queue is loaded here. Not while the player shows the
   * account's session from another device — the queue is that device's, and the session has no
   * command to reorder it there.
   */
  get shuffleAvailable() {
    return remoteView() === null && queueIndex >= 0;
  },
  /** Current repeat mode. Off while the session plays elsewhere (see below). */
  get repeat(): RepeatMode {
    return remoteView() ? 'off' : repeatMode;
  },
  /**
   * Whether Repeat can be pressed: a queue is loaded here. Disabled while the player shows the
   * account's session from another device because Connect sessions do not carry repeat commands.
   */
  get repeatAvailable(): boolean {
    return remoteView() === null && queueIndex >= 0;
  },
  /** A list's Shuffle toggle is lit: its scope's remembered setting (see {@link setShuffleFor}). */
  shuffleFor(scope: ShuffleScope): boolean {
    return shufflePrefs.isOn(scope);
  },
  setShuffleFor,
  /** AirPlay routes this device's element, which is not the one playing while another device is. */
  get airPlayAvailable() {
    return remoteView() ? false : airPlayAvailable;
  },
  /** Whether Google Cast (Chromium Web Sender SDK or Android MediaRouter) is available. */
  get castAvailable() {
    if (remoteView()) return false;
    return googleCast.available || nativeEl?.routePickerKind === 'cast';
  },
  /** Whether playback is currently connected to a Google Cast receiver. */
  get castConnected() {
    return remoteView() ? false : googleCast.connected;
  },
  /** Whether a Google Cast receiver connection is in progress. */
  get castConnecting() {
    return remoteView() ? false : googleCast.connecting;
  },
  /** Friendly name of the active Google Cast receiver, e.g. "Living Room Speaker". */
  get castDeviceName(): string | null {
    return remoteView() ? null : googleCast.deviceName;
  },
  /** Discovered or recently connected Cast receivers for the unified device picker. */
  get castReceivers(): readonly CastReceiverInfo[] {
    return remoteView() ? [] : googleCast.receivers;
  },
  get isPanelMounted() {
    return panelMountedCount > 0;
  },
  get isMiniPlayerDismissed() {
    return miniPlayerDismissed;
  },
  /**
   * The songs queued after the loaded one on THIS device. Empty while the session plays elsewhere:
   * the session carries only the other device's position, not its queue.
   */
  get upNext(): readonly PlayerSong[] {
    if (remoteView()) return [];
    return queueIndex < 0 ? [] : queue.slice(queueIndex + 1);
  },
  /** Count of songs queued after the loaded one on THIS device, without slicing the queue. */
  get upNextLength(): number {
    if (remoteView() || queueIndex < 0) return 0;
    return Math.max(0, queue.length - queueIndex - 1);
  },
  /** First `limit` songs queued after the loaded one on THIS device. */
  upNextSlice(limit: number): readonly PlayerSong[] {
    if (remoteView() || queueIndex < 0 || limit <= 0) return [];
    return queue.slice(queueIndex + 1, queueIndex + 1 + limit);
  },
  /**
   * Read-only Repeat All loop preview on THIS device: tracks before the current one
   * (`queue[0..queueIndex - 1]`), or `[currentSong]` for a single-track queue. Empty outside
   * local Repeat All sessions so `upNext` keeps its exact 0-based editable indices.
   */
  get repeatLoop(): readonly PlayerSong[] {
    if (remoteView() || repeatMode !== 'all' || queueIndex < 0 || queue.length === 0) return [];
    return queue.length === 1 ? [queue[0]] : queue.slice(0, queueIndex);
  },
  /** Count of Repeat All loop preview entries on THIS device, without slicing the queue. */
  get repeatLoopLength(): number {
    if (remoteView() || repeatMode !== 'all' || queueIndex < 0 || queue.length === 0) return 0;
    return queue.length === 1 ? 1 : queueIndex;
  },
  /** First `limit` Repeat All loop preview entries on THIS device. */
  repeatLoopSlice(limit: number): readonly PlayerSong[] {
    if (
      remoteView() ||
      repeatMode !== 'all' ||
      queueIndex < 0 ||
      queue.length === 0 ||
      limit <= 0
    ) {
      return [];
    }
    return queue.length === 1 ? [queue[0]] : queue.slice(0, Math.min(queueIndex, limit));
  },
  /**
   * How many of `upNext`, at its head, were added by hand ("Next in queue"); the rest is the list
   * and the station's additions. Zero while the session plays elsewhere.
   */
  get upNextAdded(): number {
    if (remoteView() || queueIndex < 0) return 0;
    return queuedCount(queueIndex, queuedBlock);
  },
  /**
   * Where the added songs begin in `upNext`. Normally 0; a Previous that stepped back past them
   * leaves the song it stepped back from in front of them.
   */
  get upNextAddedFrom(): number {
    if (remoteView() || queueIndex < 0) return 0;
    return queuedRange(queueIndex, queuedBlock).from - queueIndex - 1;
  },
  /** Whether the queue view can edit the queue (see `queueEditable`). */
  get queueEditable(): boolean {
    return queueEditable();
  },
  saveForHandoff: () => persistPlayback(true),
  reconcileOfflineQueue,
  addToQueue,
  addManyToQueue,
  removeFromQueue,
  restoreRemovedFromQueue,
  moveInQueue,
  clearAddedToQueue,
  restoreAddedToQueue,
  skipToInQueue,
  skipToRepeatLoop,
  playSong,
  startQueue,
  playNext,
  moveOnFromRemovedSong,
  playPrevious,
  toggleShuffle,
  cycleRepeat,
  pause,
  pauseLocal,
  onLocalPlay,
  onVolumeChange,
  resume,
  togglePlay,
  seek,
  setVolume,
  setPlaybackRate,
  setSleepTimer,
  adjustSleepTimer,
  setSleepTimerEndOfTrack,
  cancelSleepTimer,
  toggleMute,
  showAirPlayPicker,
  initCast: initGoogleCast,
  startCasting,
  stopCasting,
  dismissMiniPlayer,
  restoreMiniPlayer,
  stop,
  registerPanel
};

import {
  convertedStreamUrl,
  createUnplayableFormats,
  needsConversion,
  type UnplayableFormats
} from '#lib/audio-formats.ts';
import type { PlaybackStatus } from '#lib/playback-status.ts';
import { previousAction } from '#lib/player-seek.ts';
import { shuffleUpcoming, startShuffled, unshuffle } from '#lib/player-shuffle.ts';
import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';

export interface ShareAudioTrack {
  id: number;
  title: string;
  artist: string;
  streamUrl: string;
  coverUrl: string | null;
  album: string | null;
  format: string | null;
  durationSeconds?: number | null;
}

export interface ShareAudioControllerOptions {
  createAudio?: () => HTMLAudioElement;
  storage?: Storage | null;
  userAgent?: string;
}

export interface ShareAudioController extends SharePlaybackBridge {
  readonly currentSong: ShareAudioTrack | null;
  readonly loadingSongId: number | null;
  readonly queue: readonly ShareAudioTrack[];
  readonly queueIndex: number;
  readonly upNext: readonly ShareAudioTrack[];
  readonly shuffle: boolean;
  readonly shuffleAvailable: boolean;
  readonly airPlayAvailable: boolean;
  playTrack(
    track: ShareAudioTrack,
    tracks: readonly ShareAudioTrack[],
    options?: { shuffle?: boolean; startTimeSeconds?: number }
  ): Promise<void>;
  skipToInQueue(upNextIndex: number): void;
  toggleShuffle(): void;
  previewStep(direction: 'next' | 'previous'): ShareAudioTrack | null;
  showAirPlayPicker(): void;
  destroy(): void;
}

const MEDIA_ERR_DECODE = 3;
const MEDIA_ERR_SRC_NOT_SUPPORTED = 4;
const BUFFERING_DELAY_MS = 250;
const MIN_RATE = 0.5;
const MAX_RATE = 2;

function clamp(value: number, min: number, max: number): number {
  if (!Number.isFinite(value)) return min;
  return Math.max(min, Math.min(max, value));
}

function isAbortError(err: unknown): boolean {
  return (err instanceof DOMException || err instanceof Error) && err.name === 'AbortError';
}

function getMediaSession(): MediaSession | null {
  if (typeof navigator === 'undefined' || !('mediaSession' in navigator)) return null;
  return navigator.mediaSession;
}

/**
 * Standalone HTMLAudioElement playback controller for `/share/[token]`.
 *
 * Keeps anonymous share playback isolated from `playerStore` (which pulls native audio plugins,
 * Connect device sync, library queues, skip outbox, and wake guards).
 */
export function createShareAudioController(
  options: ShareAudioControllerOptions = {}
): ShareAudioController {
  let currentSong = $state<ShareAudioTrack | null>(null);
  let loadingSongId = $state<number | null>(null);
  let isPlaying = $state(false);
  let currentTime = $state(0);
  let duration = $state(0);
  let playbackStatus = $state<PlaybackStatus>('idle');
  let volume = $state(1);
  let playbackRate = $state(1);
  let queue = $state.raw<ShareAudioTrack[]>([]);
  let queueIndex = $state(-1);
  let shuffle = $state(false);
  let airPlayAvailable = $state(false);

  let unshuffledQueue: ShareAudioTrack[] | null = null;
  let audioEl: HTMLAudioElement | null = null;
  let wantsPlayback = false;
  let lastNonZeroVolume = 1;
  let sourceIsConverted = false;
  /** The loaded source gave its own metadata; `duration` starts out as the server's figure. */
  let metadataLoaded = false;
  let loadGeneration = 0;
  let pendingStartTime: { gen: number; seconds: number } | null = null;
  let suspectedFormat: {
    songId: number;
    format: string;
    originalReachable: Promise<boolean>;
  } | null = null;
  let bufferingTimer: ReturnType<typeof setTimeout> | null = null;
  let rafId: number | null = null;
  let unplayableCache: UnplayableFormats | null = null;
  let destroyed = false;

  const listeners: Array<{ target: EventTarget; type: string; handler: EventListener }> = [];

  function addListener(target: EventTarget, type: string, handler: EventListener) {
    target.addEventListener(type, handler);
    listeners.push({ target, type, handler });
  }

  function unplayableFormats(): UnplayableFormats {
    if (!unplayableCache) {
      let storage: Storage | null = null;
      if (options.storage !== undefined) {
        storage = options.storage;
      } else if (typeof localStorage !== 'undefined') {
        try {
          storage = localStorage;
        } catch {
          storage = null;
        }
      }
      const userAgent =
        options.userAgent ?? (typeof navigator !== 'undefined' ? navigator.userAgent : '');
      unplayableCache = createUnplayableFormats(storage, userAgent);
    }
    return unplayableCache;
  }

  function clearBufferingTimer() {
    if (bufferingTimer !== null) {
      clearTimeout(bufferingTimer);
      bufferingTimer = null;
    }
  }

  function scheduleBuffering() {
    clearBufferingTimer();
    if (!wantsPlayback) return;
    bufferingTimer = setTimeout(() => {
      bufferingTimer = null;
      if (wantsPlayback && playbackStatus !== 'failed') {
        playbackStatus = 'buffering';
      }
    }, BUFFERING_DELAY_MS);
  }

  function stopRaf() {
    if (rafId !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(rafId);
    }
    rafId = null;
  }

  function startRaf() {
    stopRaf();
    if (typeof requestAnimationFrame !== 'function') return;
    const tick = () => {
      rafId = null;
      if (!audioEl || !isPlaying || destroyed) return;
      currentTime = audioEl.currentTime;
      if (typeof document === 'undefined' || !document.hidden) {
        rafId = requestAnimationFrame(tick);
      }
    };
    rafId = requestAnimationFrame(tick);
  }

  function effectiveDuration(): number {
    if (Number.isFinite(duration) && duration > 0) return duration;
    return currentSong?.durationSeconds && currentSong.durationSeconds > 0
      ? currentSong.durationSeconds
      : 0;
  }

  function updatePositionState() {
    const ms = getMediaSession();
    if (!ms?.setPositionState) return;
    const dur = effectiveDuration();
    if (!Number.isFinite(dur) || dur <= 0) return;
    const pos = audioEl?.currentTime ?? currentTime;
    try {
      ms.setPositionState({
        duration: dur,
        position: clamp(pos, 0, dur),
        playbackRate
      });
    } catch {
      // Some browsers throw if duration/position is not yet valid.
    }
  }

  function updateMediaMetadata(song: ShareAudioTrack) {
    const ms = getMediaSession();
    if (!ms || typeof MediaMetadata === 'undefined') return;
    const artwork = song.coverUrl
      ? [{ src: song.coverUrl, sizes: '512x512', type: 'image/webp' }]
      : [];
    ms.metadata = new MediaMetadata({
      title: song.title,
      artist: song.artist,
      album: song.album ?? '',
      artwork
    });
  }

  function setMediaPlaybackState(state: MediaSessionPlaybackState) {
    const ms = getMediaSession();
    if (!ms) return;
    try {
      ms.playbackState = state;
    } catch {
      // Ignore unsupported browsers.
    }
  }

  function hasPrevious(): boolean {
    return queueIndex >= 0;
  }

  function hasNext(): boolean {
    return queueIndex >= 0 && queueIndex < queue.length - 1;
  }

  function refreshActionHandlers() {
    const ms = getMediaSession();
    if (!ms) return;
    const set = (action: MediaSessionAction, handler: MediaSessionActionHandler | null) => {
      try {
        ms.setActionHandler(action, handler);
      } catch {
        // Action unsupported by this browser — ignore.
      }
    };
    set('play', () => {
      void resume();
    });
    set('pause', () => {
      pause();
    });
    set('previoustrack', hasPrevious() ? () => playPrevious() : null);
    set('nexttrack', hasNext() ? () => playNext() : null);
    set('seekto', (details) => {
      if (typeof details.seekTime === 'number') seek(details.seekTime);
    });
  }

  function clearActionHandlers() {
    const ms = getMediaSession();
    if (!ms) return;
    for (const action of [
      'play',
      'pause',
      'previoustrack',
      'nexttrack',
      'seekto'
    ] as MediaSessionAction[]) {
      try {
        ms.setActionHandler(action, null);
      } catch {
        // Ignore.
      }
    }
    setMediaPlaybackState('none');
  }

  function streamSourceFor(song: ShareAudioTrack): { url: string; converted: boolean } {
    const el = audioEl;
    const canPlayType =
      el && typeof el.canPlayType === 'function' ? (type: string) => el.canPlayType(type) : null;
    return needsConversion(song.format, canPlayType, unplayableFormats())
      ? { url: convertedStreamUrl(song.streamUrl), converted: true }
      : { url: song.streamUrl, converted: false };
  }

  function confirmSuspectedFormat() {
    const suspect = suspectedFormat;
    if (!suspect || !sourceIsConverted || currentSong?.id !== suspect.songId) return;
    suspectedFormat = null;
    void suspect.originalReachable.then((reachable) => {
      if (reachable) unplayableFormats().add(suspect.format);
    });
  }

  function fallBackToConverted(): boolean {
    const el = audioEl;
    const song = currentSong;
    if (!el || !song || sourceIsConverted) return false;
    const code = el.error?.code;
    if (code !== MEDIA_ERR_DECODE && code !== MEDIA_ERR_SRC_NOT_SUPPORTED) return false;

    suspectedFormat =
      song.format && !metadataLoaded && typeof fetch === 'function'
        ? {
            songId: song.id,
            format: song.format,
            originalReachable: fetch(song.streamUrl, { headers: { Range: 'bytes=0-0' } }).then(
              (res) => res.ok,
              () => false
            )
          }
        : null;

    const position = currentTime;
    sourceIsConverted = true;
    metadataLoaded = false;
    el.src = convertedStreamUrl(song.streamUrl);
    el.load();
    if (position > 0) el.currentTime = position;
    if (wantsPlayback) void playElement();
    return true;
  }

  function ensureAudioEl(): HTMLAudioElement | null {
    if (destroyed) return null;
    if (audioEl) return audioEl;
    if (!options.createAudio && typeof Audio === 'undefined') return null;

    const el = options.createAudio ? options.createAudio() : new Audio();
    el.preload = 'metadata';
    el.volume = volume;
    el.defaultPlaybackRate = playbackRate;
    el.playbackRate = playbackRate;
    if ('preservesPitch' in el) {
      el.preservesPitch = true;
    }

    if (typeof window !== 'undefined' && 'WebKitPlaybackTargetAvailabilityEvent' in window) {
      el.setAttribute('x-webkit-airplay', 'allow');
      addListener(el, 'webkitplaybacktargetavailabilitychanged', (event) => {
        airPlayAvailable =
          (event as Event & { availability?: string }).availability === 'available';
      });
    }

    addListener(el, 'loadedmetadata', () => {
      metadataLoaded = true;
      if (Number.isFinite(el.duration) && el.duration > 0) {
        duration = el.duration;
      }
      if (pendingStartTime && pendingStartTime.gen === loadGeneration) {
        const target =
          Number.isFinite(el.duration) && el.duration > 0
            ? clamp(pendingStartTime.seconds, 0, el.duration)
            : Math.max(0, pendingStartTime.seconds);
        pendingStartTime = null;
        el.currentTime = target;
        currentTime = target;
      }
      confirmSuspectedFormat();
      updatePositionState();
    });

    addListener(el, 'loadstart', () => {
      if (wantsPlayback) scheduleBuffering();
    });

    addListener(el, 'waiting', () => {
      if (wantsPlayback) scheduleBuffering();
    });

    addListener(el, 'playing', () => {
      clearBufferingTimer();
      loadingSongId = null;
      isPlaying = true;
      playbackStatus = 'playing';
      currentTime = el.currentTime;
      setMediaPlaybackState('playing');
      updatePositionState();
      startRaf();
    });

    addListener(el, 'canplay', () => {
      clearBufferingTimer();
      if (playbackStatus === 'buffering' && !wantsPlayback) {
        playbackStatus = 'paused';
      }
    });

    addListener(el, 'pause', () => {
      clearBufferingTimer();
      stopRaf();
      isPlaying = false;
      currentTime = el.currentTime;
      if (playbackStatus !== 'failed' && currentSong !== null) {
        playbackStatus = 'paused';
      }
      setMediaPlaybackState('paused');
      updatePositionState();
    });

    addListener(el, 'timeupdate', () => {
      currentTime = el.currentTime;
    });

    addListener(el, 'ended', () => {
      clearBufferingTimer();
      stopRaf();
      if (hasNext()) {
        playNext();
      } else {
        wantsPlayback = false;
        isPlaying = false;
        playbackStatus = 'paused';
        setMediaPlaybackState('paused');
      }
    });

    addListener(el, 'error', () => {
      clearBufferingTimer();
      stopRaf();
      isPlaying = false;
      loadingSongId = null;
      if (fallBackToConverted()) return;
      wantsPlayback = false;
      playbackStatus = 'failed';
      setMediaPlaybackState('paused');
    });

    if (typeof document !== 'undefined') {
      addListener(document, 'visibilitychange', () => {
        if (!document.hidden && isPlaying) {
          startRaf();
        }
      });
    }

    audioEl = el;
    return el;
  }

  async function playElement(): Promise<void> {
    const el = ensureAudioEl();
    if (!el) return;
    try {
      await el.play();
    } catch (err) {
      if (isAbortError(err)) return;
      // A file that did not load reports through the element's `error` event, which owns that state.
      if (!(err instanceof DOMException && err.name === 'NotAllowedError')) return;
      clearBufferingTimer();
      stopRaf();
      wantsPlayback = false;
      isPlaying = false;
      loadingSongId = null;
      playbackStatus = 'paused';
    }
  }

  function loadAndPlayAt(index: number, startTimeSeconds?: number): Promise<void> {
    const song = queue[index];
    if (!song) return Promise.resolve();
    const el = ensureAudioEl();
    if (!el) return Promise.resolve();

    loadGeneration += 1;
    const gen = loadGeneration;
    queueIndex = index;
    currentSong = song;
    loadingSongId = song.id;
    currentTime = startTimeSeconds ? Math.max(0, startTimeSeconds) : 0;
    duration = song.durationSeconds && song.durationSeconds > 0 ? song.durationSeconds : 0;
    wantsPlayback = true;
    suspectedFormat = null;
    clearBufferingTimer();
    playbackStatus = 'buffering';

    const source = streamSourceFor(song);
    sourceIsConverted = source.converted;
    metadataLoaded = false;
    pendingStartTime =
      startTimeSeconds != null && startTimeSeconds > 0 ? { gen, seconds: startTimeSeconds } : null;

    el.src = source.url;
    el.defaultPlaybackRate = playbackRate;
    el.playbackRate = playbackRate;
    el.load();

    updateMediaMetadata(song);
    refreshActionHandlers();
    scheduleBuffering();
    return playElement();
  }

  async function playTrack(
    track: ShareAudioTrack,
    tracks: readonly ShareAudioTrack[],
    playOptions?: { shuffle?: boolean; startTimeSeconds?: number }
  ): Promise<void> {
    const list = tracks.length > 0 ? tracks.slice() : [track];
    const index = Math.max(
      0,
      list.findIndex((t) => t.id === track.id)
    );
    const shouldShuffle = Boolean(playOptions?.shuffle && list.length > 1);
    unshuffledQueue = list;
    shuffle = shouldShuffle;
    if (shouldShuffle) {
      queue = startShuffled(list, index);
      await loadAndPlayAt(0, playOptions?.startTimeSeconds);
    } else {
      queue = list;
      await loadAndPlayAt(index, playOptions?.startTimeSeconds);
    }
  }

  function pause() {
    wantsPlayback = false;
    clearBufferingTimer();
    stopRaf();
    audioEl?.pause();
    isPlaying = false;
    if (currentSong) playbackStatus = 'paused';
    setMediaPlaybackState('paused');
  }

  async function resume(): Promise<void> {
    if (!currentSong) return;
    const el = ensureAudioEl();
    if (!el) return;
    if (playbackStatus === 'failed') {
      await loadAndPlayAt(queueIndex, currentTime);
      return;
    }
    wantsPlayback = true;
    scheduleBuffering();
    await playElement();
  }

  function togglePlay() {
    if (isPlaying || wantsPlayback) {
      pause();
    } else {
      void resume();
    }
  }

  function seek(seconds: number) {
    if (!currentSong) return;
    const dur = effectiveDuration();
    const target = dur > 0 ? clamp(seconds, 0, dur) : Math.max(0, seconds);
    currentTime = target;
    if (audioEl) {
      if (audioEl.readyState >= 1) {
        audioEl.currentTime = target;
      } else {
        pendingStartTime = { gen: loadGeneration, seconds: target };
      }
    }
    updatePositionState();
  }

  function playNext() {
    if (!hasNext()) return;
    void loadAndPlayAt(queueIndex + 1);
  }

  function playPrevious() {
    const action = previousAction(currentTime, queueIndex);
    if (action === 'none') return;
    if (action === 'restart') {
      seek(0);
      if (!isPlaying && currentSong) void resume();
      return;
    }
    void loadAndPlayAt(queueIndex - 1);
  }

  function skipToInQueue(upNextIndex: number) {
    const targetIndex = queueIndex + 1 + upNextIndex;
    if (targetIndex < 0 || targetIndex >= queue.length) return;
    void loadAndPlayAt(targetIndex);
  }

  function toggleShuffle() {
    if (queue.length <= 1 || queueIndex < 0) return;
    if (shuffle) {
      shuffle = false;
      if (unshuffledQueue) {
        queue = unshuffle(queue, queueIndex, unshuffledQueue);
      }
    } else {
      shuffle = true;
      queue = shuffleUpcoming(queue, queueIndex);
    }
    refreshActionHandlers();
  }

  function setVolume(vol: number) {
    const clamped = clamp(vol, 0, 1);
    volume = clamped;
    if (clamped > 0) lastNonZeroVolume = clamped;
    if (audioEl) audioEl.volume = clamped;
  }

  function toggleMute() {
    if (volume > 0) setVolume(0);
    else setVolume(lastNonZeroVolume > 0 ? lastNonZeroVolume : 0.8);
  }

  function setPlaybackRate(rate: number) {
    const clamped = clamp(rate, MIN_RATE, MAX_RATE);
    playbackRate = clamped;
    if (audioEl) {
      audioEl.defaultPlaybackRate = clamped;
      audioEl.playbackRate = clamped;
    }
    updatePositionState();
  }

  function previewStep(direction: 'next' | 'previous'): ShareAudioTrack | null {
    if (queueIndex < 0) return null;
    if (direction === 'next') {
      return queue[queueIndex + 1] ?? null;
    }
    const action = previousAction(currentTime, queueIndex);
    if (action === 'previous') return queue[queueIndex - 1] ?? null;
    return null;
  }

  function showAirPlayPicker() {
    const el = audioEl as
      | (HTMLAudioElement & { webkitShowPlaybackTargetPicker?: () => void })
      | null;
    el?.webkitShowPlaybackTargetPicker?.();
  }

  function destroy() {
    if (destroyed) return;
    destroyed = true;
    wantsPlayback = false;
    clearBufferingTimer();
    stopRaf();
    for (const { target, type, handler } of listeners) {
      target.removeEventListener(type, handler);
    }
    listeners.length = 0;
    if (audioEl) {
      audioEl.pause();
      audioEl.removeAttribute('src');
      audioEl.load();
      audioEl = null;
    }
    clearActionHandlers();
  }

  return {
    get currentSong() {
      return currentSong;
    },
    get loadingSongId() {
      return loadingSongId;
    },
    get isPlaying() {
      return isPlaying;
    },
    get currentTime() {
      return currentTime;
    },
    get duration() {
      return duration;
    },
    get playbackStatus() {
      return playbackStatus;
    },
    get playbackRate() {
      return playbackRate;
    },
    get speedAdjustable() {
      return true;
    },
    get volume() {
      return volume;
    },
    get queue() {
      return queue;
    },
    get queueIndex() {
      return queueIndex;
    },
    get upNext() {
      return queueIndex >= 0 ? queue.slice(queueIndex + 1) : [];
    },
    get shuffle() {
      return shuffle;
    },
    get shuffleAvailable() {
      return queue.length > 1;
    },
    get hasPrevious() {
      return hasPrevious();
    },
    get hasNext() {
      return hasNext();
    },
    get airPlayAvailable() {
      return airPlayAvailable;
    },
    playTrack,
    togglePlay,
    pause,
    resume,
    seek,
    playNext,
    playPrevious,
    skipToInQueue,
    toggleShuffle,
    setVolume,
    toggleMute,
    setPlaybackRate,
    previewStep,
    showAirPlayPicker,
    destroy
  };
}

import { browser } from '$app/env';
import { playerStore, type PlayerSong } from './player.svelte';

export type InboxPreviewStatus = 'idle' | 'loading' | 'playing' | 'error';

const MEDIA_ERR_ABORTED = 1;
const MEDIA_ERR_NETWORK = 2;
const MEDIA_ERR_DECODE = 3;
const MEDIA_ERR_SRC_NOT_SUPPORTED = 4;

let currentSong = $state<PlayerSong | null>(null);
let status = $state<InboxPreviewStatus>('idle');
let errorMessage = $state<string | null>(null);

let audioEl: HTMLAudioElement | null = null;
let activeGeneration = 0;
let unsubLocalPlay: (() => void) | null = null;
let unsubVolume: (() => void) | null = null;

function clampVolume(volume: number): number {
  if (!Number.isFinite(volume)) return 1;
  return Math.max(0, Math.min(1, volume));
}

function isSameSong(a: PlayerSong | null, b: PlayerSong): boolean {
  return a !== null && a.id === b.id && a.streamUrl === b.streamUrl;
}

function mediaErrorMessage(error: { code?: number } | null | undefined): string {
  switch (error?.code) {
    case MEDIA_ERR_NETWORK:
      return 'Network error while loading audio preview.';
    case MEDIA_ERR_DECODE:
      return 'Could not decode this audio file.';
    case MEDIA_ERR_SRC_NOT_SUPPORTED:
      return 'Audio preview could not be loaded.';
    case MEDIA_ERR_ABORTED:
      return 'Audio preview loading was interrupted.';
    default:
      return 'Could not load audio preview.';
  }
}

function playRejectionMessage(err: unknown): string {
  if (err instanceof DOMException && err.name === 'NotAllowedError') {
    return 'Playback was blocked by the browser.';
  }
  return 'Could not play audio preview.';
}

function syncVolume(volume: number) {
  if (audioEl) {
    audioEl.volume = clampVolume(volume);
  }
}

function ensureAudioEl(): HTMLAudioElement | null {
  if (!browser || typeof Audio === 'undefined') return null;
  if (audioEl) return audioEl;

  const el = new Audio();
  el.preload = 'auto';
  el.volume = clampVolume(playerStore.volume);

  el.addEventListener('playing', () => {
    if (currentSong === null || status === 'idle') return;
    status = 'playing';
    errorMessage = null;
  });

  el.addEventListener('waiting', () => {
    if (currentSong === null || status === 'idle' || status === 'error') return;
    status = 'loading';
  });

  el.addEventListener('ended', () => {
    if (currentSong === null || status === 'idle') return;
    activeGeneration += 1;
    currentSong = null;
    status = 'idle';
    errorMessage = null;
  });

  el.addEventListener('pause', () => {
    // External pause (e.g. OS audio interruption) while actively playing resets UI cleanly.
    if (status !== 'playing') return;
    activeGeneration += 1;
    currentSong = null;
    status = 'idle';
    errorMessage = null;
  });

  el.addEventListener('error', () => {
    if (currentSong === null || status === 'idle') return;
    status = 'error';
    errorMessage = mediaErrorMessage(el.error);
  });

  audioEl = el;
  unsubLocalPlay = playerStore.onLocalPlay?.(() => stop()) ?? null;
  unsubVolume = playerStore.onVolumeChange?.((vol) => syncVolume(vol)) ?? null;
  return el;
}

/** Stop any active or loading Inbox preview and reset state to `idle`. */
function stop(): void {
  if (status === 'idle' && currentSong === null && errorMessage === null) {
    return;
  }
  activeGeneration += 1;
  currentSong = null;
  status = 'idle';
  errorMessage = null;
  if (audioEl) {
    audioEl.pause();
    audioEl.removeAttribute('src');
    audioEl.load();
  }
}

/**
 * Toggle an isolated Inbox preview for `song`:
 * - clicking while playing pauses/stops the preview
 * - clicking while loading cancels the load cleanly
 * - clicking while in error retries playback
 * - clicking a different song switches the preview to that song
 */
async function toggle(song: PlayerSong): Promise<void> {
  if (isSameSong(currentSong, song) && (status === 'playing' || status === 'loading')) {
    stop();
    return;
  }

  const el = ensureAudioEl();
  if (!el) return;

  const gen = ++activeGeneration;
  playerStore.pauseLocal?.();

  currentSong = song;
  status = 'loading';
  errorMessage = null;

  const { url } = playerStore.sourceFor(song);
  el.volume = clampVolume(playerStore.volume);
  el.pause();
  el.src = url;
  el.load();

  try {
    await el.play();
    if (gen !== activeGeneration) return;
    if ((status as InboxPreviewStatus) === 'loading') {
      status = 'playing';
      errorMessage = null;
    }
  } catch (err: unknown) {
    if (gen !== activeGeneration) return;
    if ((status as InboxPreviewStatus) !== 'error') {
      status = 'error';
      errorMessage = playRejectionMessage(err);
    }
  }
}

/** Lightweight isolated audio preview store for Inbox triage views. */
export const inboxPreviewStore = {
  get currentSong(): PlayerSong | null {
    return currentSong;
  },
  get status(): InboxPreviewStatus {
    return status;
  },
  get errorMessage(): string | null {
    return errorMessage;
  },
  toggle,
  stop,
  /** Release subscriptions (primarily for tests). */
  dispose(): void {
    stop();
    unsubLocalPlay?.();
    unsubLocalPlay = null;
    unsubVolume?.();
    unsubVolume = null;
    audioEl = null;
  }
};

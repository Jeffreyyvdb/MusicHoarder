import { browser } from '$app/env';
import { fetchCastStreamToken } from '#lib/api/cast.ts';
import { isNativeShell } from '#lib/native/shell.ts';

const CAST_SENDER_SDK_URL =
  'https://www.gstatic.com/cv/js/sender/v1/cast_sender.js?loadCastFramework=1';
const GCAST_CALLBACK_KEY = '__onGCastApiAvailable';

export type CastConnectionState =
  | 'NO_DEVICES_AVAILABLE'
  | 'NOT_CONNECTED'
  | 'CONNECTING'
  | 'CONNECTED';

export interface CastReceiverInfo {
  id: string;
  name: string;
  subtitle: string;
  connected: boolean;
}

export interface CastTrackMetadata {
  id: number;
  title: string;
  artist: string;
  album: string;
}

interface CastDeviceLike {
  friendlyName?: string;
}

interface CastSessionLike {
  getCastDevice?: () => CastDeviceLike | null;
  loadMedia: (request: unknown) => Promise<void>;
  endSession: (stopCasting: boolean) => void;
}

interface CastContextLike {
  setOptions: (options: Record<string, unknown>) => void;
  getCastState: () => CastConnectionState;
  getCurrentSession: () => CastSessionLike | null;
  requestSession: () => Promise<void>;
  addEventListener: (type: string, handler: (event: Record<string, unknown>) => void) => void;
}

interface RemotePlayerLike {
  isConnected: boolean;
  isMediaLoaded: boolean;
  isPaused: boolean;
  isMuted: boolean;
  currentTime: number;
  duration: number;
  volumeLevel: number;
  playerState: string | null;
  mediaInfo?: { contentId?: string } | null;
}

interface RemotePlayerControllerLike {
  addEventListener: (type: string, handler: (event?: Record<string, unknown>) => void) => void;
  playOrPause: () => void;
  seek: () => void;
  setVolumeLevel: () => void;
  muteOrUnmute: () => void;
}

interface CastFrameworkGlobal {
  CastContext: {
    getInstance: () => CastContextLike;
  };
  CastContextEventType: {
    CAST_STATE_CHANGED: string;
    SESSION_STATE_CHANGED: string;
  };
  RemotePlayer: new () => RemotePlayerLike;
  RemotePlayerController: new (player: RemotePlayerLike) => RemotePlayerControllerLike;
  RemotePlayerEventType: {
    IS_CONNECTED_CHANGED: string;
    IS_PAUSED_CHANGED: string;
    IS_MUTED_CHANGED: string;
    CURRENT_TIME_CHANGED: string;
    DURATION_CHANGED: string;
    VOLUME_LEVEL_CHANGED: string;
    PLAYER_STATE_CHANGED: string;
  };
}

interface ChromeCastMediaGlobal {
  DEFAULT_MEDIA_RECEIVER_APP_ID: string;
  MediaInfo: new (
    contentId: string,
    contentType: string
  ) => {
    metadata: unknown;
    streamType: string;
  };
  MusicTrackMediaMetadata: new () => {
    title: string;
    artist: string;
    albumName: string;
    images: unknown[];
  };
  LoadRequest: new (mediaInfo: unknown) => {
    autoplay: boolean;
    currentTime: number;
  };
  StreamType: {
    BUFFERED: string;
  };
}

interface ChromeCastGlobal {
  AutoJoinPolicy: {
    ORIGIN_SCOPED: string;
  };
  Image: new (url: string) => unknown;
  media: ChromeCastMediaGlobal;
}

/**
 * Returns true when running in a Chromium-family desktop/mobile browser that supports the
 * Google Cast Web Sender SDK (excludes Firefox, Safari, iOS WebKit, and the Capacitor shell).
 */
export function isChromiumCastBrowser(
  nav: { userAgent?: string } | undefined = typeof navigator !== 'undefined'
    ? navigator
    : undefined,
  win: object | undefined = typeof window !== 'undefined' ? window : undefined
): boolean {
  if (!win || !nav?.userAgent) return false;
  if (isNativeShell()) return false;
  const ua = nav.userAgent;
  if (/Firefox|FxiOS|CriOS|EdgiOS/i.test(ua)) return false;
  const isSafariOnly = /Safari/i.test(ua) && !/Chrome|Chromium|Edg|OPR|Brave/i.test(ua);
  if (isSafariOnly) return false;
  return /Chrome|Chromium|Edg|OPR/i.test(ua) || Boolean(Reflect.get(win, 'chrome'));
}

function getCastFramework(): CastFrameworkGlobal | null {
  if (typeof window === 'undefined') return null;
  const castObj = Reflect.get(window, 'cast') as { framework?: CastFrameworkGlobal } | undefined;
  return castObj?.framework ?? null;
}

function getChromeCast(): ChromeCastGlobal | null {
  if (typeof window === 'undefined') return null;
  const chromeObj = Reflect.get(window, 'chrome') as { cast?: ChromeCastGlobal } | undefined;
  return chromeObj?.cast ?? null;
}

function toAbsoluteUrl(relativeOrAbsolute: string): string {
  if (/^https?:\/\//i.test(relativeOrAbsolute)) return relativeOrAbsolute;
  if (typeof window === 'undefined') return relativeOrAbsolute;
  return new URL(relativeOrAbsolute, window.location.origin).toString();
}

export interface CastLifecycleHooks {
  onConnected?: (deviceName: string) => void;
  onDisconnected?: (lastPositionSeconds: number) => void;
  onTrackEnded?: () => void;
}

let sdkRequested = false;
let sdkInitialized = false;
let castContext: CastContextLike | null = null;
let remotePlayer: RemotePlayerLike | null = null;
let remoteController: RemotePlayerControllerLike | null = null;
let hooks: CastLifecycleHooks = {};
let lastKnownPosition = 0;
let hadMediaLoaded = false;

let castState = $state<CastConnectionState>('NO_DEVICES_AVAILABLE');
let deviceName = $state<string | null>(null);
let isPlaying = $state(false);
let currentTime = $state(0);
let duration = $state(0);
let volume = $state(1);
let muted = $state(false);
let knownReceivers = $state<CastReceiverInfo[]>([]);

function updateDeviceFromSession() {
  const session = castContext?.getCurrentSession() ?? null;
  const friendlyName = session?.getCastDevice?.()?.friendlyName?.trim() || null;
  deviceName = friendlyName;
  if (friendlyName) {
    const id = `cast:${friendlyName.toLowerCase()}`;
    const existing = knownReceivers
      .filter((r) => r.id !== id)
      .map((r) => ({ ...r, connected: false }));
    knownReceivers = [
      { id, name: friendlyName, subtitle: 'Chromecast', connected: castState === 'CONNECTED' },
      ...existing
    ];
  } else {
    knownReceivers = knownReceivers.map((r) => ({ ...r, connected: false }));
  }
}

function syncRemotePlayerState() {
  const player = remotePlayer;
  if (!player) return;
  if (Number.isFinite(player.currentTime) && player.currentTime >= 0) {
    currentTime = player.currentTime;
    lastKnownPosition = player.currentTime;
  }
  if (Number.isFinite(player.duration) && player.duration >= 0) {
    duration = player.duration;
  }
  if (Number.isFinite(player.volumeLevel)) {
    volume = Math.max(0, Math.min(1, player.volumeLevel));
  }
  muted = Boolean(player.isMuted);
  isPlaying = Boolean(player.isConnected && player.isMediaLoaded && !player.isPaused);
}

function bindCastFramework() {
  if (sdkInitialized) return;
  const framework = getCastFramework();
  const chromeCast = getChromeCast();
  if (!framework || !chromeCast) return;

  try {
    const ctx = framework.CastContext.getInstance();
    ctx.setOptions({
      receiverApplicationId: chromeCast.media.DEFAULT_MEDIA_RECEIVER_APP_ID,
      autoJoinPolicy: chromeCast.AutoJoinPolicy.ORIGIN_SCOPED
    });

    castContext = ctx;
    castState = ctx.getCastState();
    sdkInitialized = true;

    const player = new framework.RemotePlayer();
    const controller = new framework.RemotePlayerController(player);
    remotePlayer = player;
    remoteController = controller;

    ctx.addEventListener(framework.CastContextEventType.CAST_STATE_CHANGED, (event) => {
      const next = (event.castState as CastConnectionState | undefined) ?? ctx.getCastState();
      const prev = castState;
      castState = next;
      updateDeviceFromSession();

      if (next === 'CONNECTED' && prev !== 'CONNECTED') {
        hadMediaLoaded = false;
        hooks.onConnected?.(deviceName ?? 'Chromecast');
      } else if (prev === 'CONNECTED' && next !== 'CONNECTED') {
        const resumeAt = lastKnownPosition;
        isPlaying = false;
        hadMediaLoaded = false;
        hooks.onDisconnected?.(resumeAt);
      }
    });

    const events = framework.RemotePlayerEventType;
    controller.addEventListener(events.IS_PAUSED_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.IS_MUTED_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.CURRENT_TIME_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.DURATION_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.VOLUME_LEVEL_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.IS_CONNECTED_CHANGED, syncRemotePlayerState);
    controller.addEventListener(events.PLAYER_STATE_CHANGED, () => {
      syncRemotePlayerState();
      if (player.playerState === 'PLAYING' || player.playerState === 'BUFFERING') {
        hadMediaLoaded = true;
      } else if (player.playerState === 'IDLE' && hadMediaLoaded && !player.isMediaLoaded) {
        hadMediaLoaded = false;
        hooks.onTrackEnded?.();
      }
    });

    updateDeviceFromSession();
    syncRemotePlayerState();
  } catch {
    // Cast framework unavailable or blocked; degrade cleanly without console errors.
  }
}

/**
 * Lazily injects the Google Cast Web Sender SDK script on Chromium browsers.
 * Safe to call multiple times; never blocks initial page load and no-ops on Firefox/Safari.
 */
function init(lifecycleHooks: CastLifecycleHooks = {}): void {
  hooks = { ...hooks, ...lifecycleHooks };
  if (!browser || sdkRequested) return;
  if (!isChromiumCastBrowser()) return;

  sdkRequested = true;
  if (getCastFramework() && getChromeCast()) {
    bindCastFramework();
    return;
  }

  const prevCallback = Reflect.get(window, GCAST_CALLBACK_KEY) as
    | ((available: boolean) => void)
    | undefined;
  Reflect.set(window, GCAST_CALLBACK_KEY, (available: boolean) => {
    if (typeof prevCallback === 'function') prevCallback(available);
    if (available) bindCastFramework();
  });

  if (
    typeof document === 'undefined' ||
    typeof document.querySelector !== 'function' ||
    typeof document.createElement !== 'function' ||
    !document.head
  ) {
    return;
  }
  const existing = document.querySelector(`script[src="${CAST_SENDER_SDK_URL}"]`);
  if (existing) return;

  const script = document.createElement('script');
  script.src = CAST_SENDER_SDK_URL;
  script.async = true;
  script.defer = true;
  script.onerror = () => {
    // Offline or blocked by content blocker — degrade silently.
  };
  document.head.appendChild(script);
}

/** Opens the Chromium Google Cast receiver chooser dialog. */
async function requestSession(): Promise<boolean> {
  if (!castContext) return false;
  try {
    await castContext.requestSession();
    castState = castContext.getCastState();
    updateDeviceFromSession();
    return castState === 'CONNECTED';
  } catch {
    return false;
  }
}

/**
 * Fetches a short-lived signed Cast stream & cover URL for `track` and loads it onto the active
 * Chromecast session at `positionSeconds`.
 */
async function loadTrack(
  track: CastTrackMetadata,
  positionSeconds: number,
  autoplay: boolean
): Promise<boolean> {
  const session = castContext?.getCurrentSession() ?? null;
  const chromeCast = getChromeCast();
  if (!session || !chromeCast) return false;

  try {
    const token = await fetchCastStreamToken(track.id);
    const streamUrl = toAbsoluteUrl(token.streamUrl);
    const mediaInfo = new chromeCast.media.MediaInfo(streamUrl, token.contentType);
    mediaInfo.streamType = chromeCast.media.StreamType.BUFFERED;

    const metadata = new chromeCast.media.MusicTrackMediaMetadata();
    metadata.title = track.title;
    metadata.artist = track.artist;
    metadata.albumName = track.album;
    if (token.coverUrl) {
      metadata.images = [new chromeCast.Image(toAbsoluteUrl(token.coverUrl))];
    }
    mediaInfo.metadata = metadata;

    const request = new chromeCast.media.LoadRequest(mediaInfo);
    request.autoplay = autoplay;
    request.currentTime = Math.max(0, positionSeconds);

    lastKnownPosition = request.currentTime;
    currentTime = request.currentTime;
    hadMediaLoaded = false;

    await session.loadMedia(request);
    isPlaying = autoplay;
    hadMediaLoaded = true;
    return true;
  } catch {
    return false;
  }
}

function play(): void {
  if (!remotePlayer || !remoteController || !remotePlayer.isConnected) return;
  if (remotePlayer.isPaused) {
    remoteController.playOrPause();
    isPlaying = true;
  }
}

function pause(): void {
  if (!remotePlayer || !remoteController || !remotePlayer.isConnected) return;
  if (!remotePlayer.isPaused) {
    remoteController.playOrPause();
    isPlaying = false;
  }
}

function seek(timeSeconds: number): void {
  if (!remotePlayer || !remoteController || !remotePlayer.isConnected) return;
  const target = Math.max(0, timeSeconds);
  remotePlayer.currentTime = target;
  currentTime = target;
  lastKnownPosition = target;
  remoteController.seek();
}

function setVolume(vol: number): void {
  if (!remotePlayer || !remoteController || !remotePlayer.isConnected) return;
  const clamped = Math.max(0, Math.min(1, vol));
  remotePlayer.volumeLevel = clamped;
  volume = clamped;
  remoteController.setVolumeLevel();
}

function toggleMute(): void {
  if (!remotePlayer || !remoteController || !remotePlayer.isConnected) return;
  remoteController.muteOrUnmute();
  muted = !muted;
}

/** Ends the active Cast session and returns the last reported Cast timestamp in seconds. */
function stopCasting(): number {
  const resumeAt =
    remotePlayer?.isConnected && Number.isFinite(remotePlayer.currentTime)
      ? remotePlayer.currentTime
      : lastKnownPosition;
  const session = castContext?.getCurrentSession() ?? null;
  if (session) {
    try {
      session.endSession(true);
    } catch {
      // Session already closed.
    }
  }
  castState = castContext ? castContext.getCastState() : 'NOT_CONNECTED';
  if (castState === 'CONNECTED') castState = 'NOT_CONNECTED';
  isPlaying = false;
  deviceName = null;
  hadMediaLoaded = false;
  knownReceivers = knownReceivers.map((r) => ({ ...r, connected: false }));
  return Math.max(0, resumeAt);
}

/** Test-only reset helper so Vitest suites start from a clean Cast state. */
export function resetGoogleCastForTest(): void {
  sdkRequested = false;
  sdkInitialized = false;
  castContext = null;
  remotePlayer = null;
  remoteController = null;
  hooks = {};
  lastKnownPosition = 0;
  hadMediaLoaded = false;
  castState = 'NO_DEVICES_AVAILABLE';
  deviceName = null;
  isPlaying = false;
  currentTime = 0;
  duration = 0;
  volume = 1;
  muted = false;
  knownReceivers = [];
}

export const googleCast = {
  get available(): boolean {
    return castState !== 'NO_DEVICES_AVAILABLE';
  },
  get castState(): CastConnectionState {
    return castState;
  },
  get connected(): boolean {
    return castState === 'CONNECTED';
  },
  get connecting(): boolean {
    return castState === 'CONNECTING';
  },
  get deviceName(): string | null {
    return deviceName;
  },
  get receivers(): readonly CastReceiverInfo[] {
    return knownReceivers;
  },
  get isPlaying(): boolean {
    return isPlaying;
  },
  get currentTime(): number {
    return currentTime;
  },
  get duration(): number {
    return duration;
  },
  get volume(): number {
    return muted ? 0 : volume;
  },
  get muted(): boolean {
    return muted;
  },
  init,
  requestSession,
  loadTrack,
  play,
  pause,
  seek,
  setVolume,
  toggleMute,
  stopCasting
};

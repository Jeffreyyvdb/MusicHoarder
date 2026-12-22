import type { PlaybackStatus } from '#lib/playback-status.ts';

/**
 * Slim playback contract passed from `/share/[token]` into lazy-loaded video and speed controls
 * (`VideoBackdropVideo`, `VideoWatchTab`, `VideoControlBar`, `Scrubber`, `PlaybackSpeedSubmenu`,
 * `SongTransportSpeedMenu`) so they can drive `ShareAudioController` without pulling `playerStore`
 * into the share route's static closure. Authenticated surfaces omit this prop and default to
 * `playerStore`.
 */
export interface SharePlaybackBridge {
  readonly currentSong: { readonly id: number } | null;
  readonly isPlaying: boolean;
  readonly currentTime: number;
  readonly duration: number;
  readonly playbackStatus: PlaybackStatus;
  readonly playbackRate: number;
  readonly speedAdjustable: boolean;
  readonly volume: number;
  readonly hasPrevious: boolean;
  readonly hasNext: boolean;
  seek(seconds: number): void;
  setPlaybackRate(rate: number): void;
  setVolume(volume: number): void;
  toggleMute(): void;
  togglePlay(): void;
  resume(): void | Promise<void>;
  pause(): void;
  playPrevious(): void;
  playNext(): void;
}

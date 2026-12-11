/**
 * Typed playback status surfaced by `playerStore` for audio transport surfaces
 * (`MiniPlayer`, `SongTransport`, `Scrubber`).
 */
export type PlaybackStatus =
  | 'idle'
  | 'playing'
  | 'paused'
  | 'buffering'
  | 'reconnecting'
  | 'failed';

/** True while audio frames are being waited on or a dropped stream is retrying. */
export function isPlaybackBusy(status: PlaybackStatus): boolean {
  return status === 'buffering' || status === 'reconnecting';
}

/** Concise inline status cue shown in transport headers/subtitles during recovery or failure. */
export function playbackStatusLabel(status: PlaybackStatus): string | null {
  switch (status) {
    case 'reconnecting':
      return 'Reconnecting...';
    case 'failed':
      return 'Playback failed';
    default:
      return null;
  }
}

/** Accessible label for the primary Play/Pause/Spinner/Retry transport button. */
export function transportPlayAriaLabel(status: PlaybackStatus): string {
  switch (status) {
    case 'playing':
      return 'Pause';
    case 'buffering':
      return 'Buffering, click to pause';
    case 'reconnecting':
      return 'Reconnecting, click to pause';
    case 'failed':
      return 'Retry playback';
    default:
      return 'Play';
  }
}

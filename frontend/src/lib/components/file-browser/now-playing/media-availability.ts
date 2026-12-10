/**
 * What pressing a media toggle (Lyrics, Video) in Now Playing should do for the song on screen:
 * `ready` opens the mode, `offer` asks whether to fetch or generate the media first, `none` says
 * there is nothing to show, because nothing here can produce it.
 */
export type MediaAvailability = 'ready' | 'offer' | 'none';

/**
 * The press itself. A toggle that is on always turns off, whatever the song has. `explain` is a
 * toast rather than a disabled button: on a phone a disabled button gives no hover hint, so a tap
 * on it reads as broken.
 */
export function mediaPress(
  availability: MediaAvailability,
  active: boolean
): 'toggle' | 'offer' | 'explain' {
  if (active || availability === 'ready') return 'toggle';
  return availability === 'offer' ? 'offer' : 'explain';
}

export function lyricsAvailability(i: {
  hasLyrics: boolean;
  /** An AI run is in progress; Lyrics mode shows its progress. */
  busy: boolean;
  instrumental: boolean;
  canRecheck: boolean;
  canEnhance: boolean;
}): MediaAvailability {
  if (i.hasLyrics || i.busy) return 'ready';
  if (i.instrumental || (!i.canRecheck && !i.canEnhance)) return 'none';
  return 'offer';
}

export function videoAvailability(i: {
  playable: boolean;
  /** The server has answered for this song; before that nothing is known. */
  settled: boolean;
  canManage: boolean;
}): MediaAvailability {
  if (i.playable) return 'ready';
  if (!i.settled || !i.canManage) return 'none';
  return 'offer';
}

/**
 * Whether Lyrics mode survives Now Playing following playback to the next song: it stays for a
 * song that has lyrics and leaves for one that has none. That is only known once the song's own
 * lyrics answer has landed, since a cached library row can say "none" for a song the server has
 * lyrics for; until then the answer is to wait.
 */
export function lyricsOnNextSong(i: {
  lyrics: MediaAvailability;
  /** The song's own lyrics answer has arrived (or was refused). */
  settled: boolean;
}): 'stay' | 'leave' | 'wait' {
  if (!i.settled) return 'wait';
  return i.lyrics === 'ready' ? 'stay' : 'leave';
}

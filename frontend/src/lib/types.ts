export type LyricsStatus = 'NotFetched' | 'Fetched' | 'Instrumental' | 'NotFound' | 'Failed';

/**
 * How much of the lyrics on screen came from an AI. Mirrors the API's `LyricsProvenance` enum.
 *
 * - `Human` — human-contributed LRCLIB lyrics, timing untouched. No badge.
 * - `AiEnhanced` — the song's own words, re-timed by AI (a forced alignment, or a measured offset
 *   applied to an LRC that was running early or late).
 * - `AiGenerated` — an AI transcribed the audio; both the words and the timing are the machine's.
 */
export type LyricsProvenance = 'Human' | 'AiEnhanced' | 'AiGenerated';

/** Outcome of checking a stored LRC's timestamps against the audio. Mirrors the API enum. */
/**
 * A synced lyric's timing verdict. Only 'Ok' (and 'Corrected') mean the audio was heard; 'Plausible' is the free
 * checks finding nothing wrong, which an LRC a few seconds out also passes.
 */
export type LyricsSyncStatus =
  | 'NotChecked'
  | 'Plausible'
  | 'Ok'
  | 'Suspect'
  | 'Corrected'
  | 'Unverifiable';

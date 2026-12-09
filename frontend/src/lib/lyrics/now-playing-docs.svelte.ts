import type { ApiSong } from '#lib/api-client.ts';
import { lyricsFetchKey, type AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
import { createLyricsDoc, type LyricsDocApi } from '#lib/lyrics/lyrics-doc.svelte.ts';

/**
 * Now Playing's two lyrics documents: the stored LRCLIB lyrics and the AI transcription. The
 * viewer, the compare view and the ⋯ menu share them, so "Check the timing" works from the artwork
 * view too, and a remounted viewer keeps what was loaded.
 *
 * The caller's `$effect`s drive `syncToSong()` / `ensureLoaded()` on both, as do the LyricsPanels
 * that show them, in whatever order Svelte runs those effects.
 */
export function createNowPlayingLyricsDocs(opts: {
  song: () => ApiSong;
  ai: AiLyrics;
  api?: LyricsDocApi;
}) {
  const { ai } = opts;
  const hasWords = (words: string | undefined, rowSays: boolean | null | undefined) =>
    ai.lyricsSettled && ai.fetchedLyrics ? Boolean(words) : Boolean(words) || Boolean(rowSays);
  const lrclibDoc = createLyricsDoc({
    songId: () => opts.song().id,
    // The AI state's fetch key: a library refresh that changes any of the song's lyric flags starts
    // the document again, so a re-check's or timing check's result does not outlive the song's
    // lyrics changing on the server.
    key: () => lyricsFetchKey(opts.song()),
    // The AI state owns the song's lyrics answer (one fetch, its retries, refusals and remembered
    // answer), and this document shows it rather than fetching its own, so the two cannot disagree
    // or race. Library rows carry lyric flags, never text, so nothing is handed in.
    source: {
      answer: () => ai.lyricsAnswer,
      load: () => ai.lyricsLoad,
      retry: () => ai.retry()
    },
    synced: () => undefined,
    plain: () => undefined,
    // Whether the song has lyrics: its settled answer's word; before that, the words a remembered
    // answer has, or the row's flags (a remembered "none" may be out of date).
    hasSynced: () => hasWords(ai.fetchedLyrics?.synced, opts.song().hasSyncedLyrics),
    hasPlain: () => hasWords(ai.fetchedLyrics?.plain, opts.song().hasPlainLyrics),
    status: () => ai.lyricsStatus,
    provenance: () => ai.lrclibProvenance,
    trustProvidedProvenance: true,
    api: opts.api
  });
  const aiDoc = createLyricsDoc({
    songId: () => opts.song().id,
    // A fresh transcription replaces the text wholesale for the same song.
    key: () =>
      `${opts.song().id}:${ai.transcription?.at ?? ''}:${ai.transcription?.synced?.length ?? 0}:${ai.transcription?.plain?.length ?? 0}`,
    synced: () => ai.transcription?.synced,
    plain: () => ai.transcription?.plain,
    hasSynced: () => Boolean(ai.transcription?.synced),
    hasPlain: () => Boolean(ai.transcription?.plain),
    status: () => 'Fetched',
    provenance: () => ai.aiProvenance,
    trustProvidedProvenance: true,
    fetchable: false,
    api: opts.api
  });
  return { lrclibDoc, aiDoc };
}

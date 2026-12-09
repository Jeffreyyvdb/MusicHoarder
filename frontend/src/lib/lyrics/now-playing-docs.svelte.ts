import type { ApiSong } from '#lib/api-client.ts';
import type { AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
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
  const lrclibDoc = createLyricsDoc({
    songId: () => opts.song().id,
    // Never handed text: a document handed text keeps it and never fetches, so it would keep a
    // remembered answer past a refusal, and miss the source and timing verdict that only its own
    // fetch carries. It fetches the same endpoint as the AI state (one request while both are in
    // flight), shows the remembered answer meanwhile, and drops a result for another song.
    synced: () => undefined,
    plain: () => undefined,
    // Whether there is anything to fetch: the song's own lyrics response, once it lands, is fresher
    // than the library row.
    hasSynced: () =>
      ai.officialLyrics
        ? Boolean(ai.officialLyrics.synced)
        : (opts.song().hasSyncedLyrics ?? false),
    hasPlain: () =>
      ai.officialLyrics ? Boolean(ai.officialLyrics.plain) : (opts.song().hasPlainLyrics ?? false),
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

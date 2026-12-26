import { fetchCatalogLyrics, type TrackLyricsResponse } from '#lib/api-client.ts';
import { isRefusal } from '#lib/refusal.ts';
import { createLyricsDoc, type LyricsLoad } from '#lib/lyrics/lyrics-doc.svelte.ts';

/**
 * The lyrics of a song that streams from the catalog, as a document the lyrics panel shows. The
 * caller's `$effect` drives `sync()`; an answer for a song that is no longer on is dropped.
 */
export function createCatalogLyrics(catalogId: () => string) {
  let answer = $state.raw<TrackLyricsResponse | null>(null);
  let load = $state<LyricsLoad>('loading');
  // Plain, so the effect that calls `sync` does not feed itself.
  let asked: string | null = null;
  let ticket = 0;

  async function ask(id: string) {
    const mine = ++ticket;
    asked = id;
    answer = null;
    load = 'loading';
    try {
      const words = await fetchCatalogLyrics(id);
      if (mine !== ticket) return;
      answer = { ...words, id: -Number(id) };
      load = 'done';
    } catch (err) {
      if (mine === ticket) load = isRefusal(err) ? 'refused' : 'failed';
    }
  }

  const doc = createLyricsDoc({
    songId: () => -Number(catalogId()),
    source: {
      answer: () => answer,
      load: () => load,
      retry: () => void ask(catalogId())
    },
    synced: () => undefined,
    plain: () => undefined,
    hasSynced: () => undefined,
    hasPlain: () => undefined,
    status: () => 'NotFound'
  });

  return {
    doc,
    get instrumental() {
      return Boolean(answer?.isInstrumental) && !doc.hasAny;
    },
    /** The answer is in and has no words to show. */
    get none() {
      return load === 'done' && !doc.hasAny;
    },
    sync() {
      const id = catalogId();
      doc.syncToSong();
      if (asked !== id) void ask(id);
    }
  };
}

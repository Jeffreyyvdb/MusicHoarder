import { describe, expect, it, vi } from 'vitest';
import { createAiLyrics } from './ai-lyrics.svelte';
import { createNowPlayingLyricsDocs } from './now-playing-docs.svelte';
import type { LyricsDocApi } from './lyrics-doc.svelte';
import type { ApiSong, TrackLyricsResponse } from '#lib/api-client.ts';

vi.mock('svelte-sonner', () => ({ toast: vi.fn() }));

/**
 * Now Playing follows playback, so one panel, one AI state and two documents serve song after
 * song. Its own effects and those of the LyricsPanels showing the documents all fire on a song
 * change, and Svelte runs the child panel's first. Each test plays those effects by hand, in that
 * order, and checks that what ends up on screen belongs to the song on screen.
 */

const flagsOnly = (id: number): ApiSong =>
  ({
    id,
    fileName: `track-${id}.flac`,
    title: `Track ${id}`,
    hasSyncedLyrics: true,
    lyricsStatus: 'Fetched'
  }) as ApiSong;

type Order = 'child first' | 'parent first';
const orders: Order[] = ['child first', 'parent first'];

const flushMicrotasks = async () => {
  for (let i = 0; i < 5; i++) await Promise.resolve();
};

function setup(opts: {
  fetch: (id: number) => Promise<TrackLyricsResponse>;
  remembered?: (id: number) => TrackLyricsResponse | undefined;
  song?: ApiSong;
  docApi?: Partial<LyricsDocApi>;
}) {
  let song = $state(opts.song ?? flagsOnly(1));
  const fetchTrackLyrics = vi.fn(opts.fetch);
  const ai = createAiLyrics({
    song: () => song,
    isOwner: () => true,
    lyricsFeatureEnabled: () => true,
    translationFeatureEnabled: () => true,
    api: {
      fetchTrackLyrics,
      lastFetchedTrackLyrics: opts.remembered,
      transcribeSongLyrics: vi.fn(),
      translateSongLyrics: vi.fn(),
      setPreferredLyricsSource: vi.fn()
    }
  });
  const { lrclibDoc, aiDoc } = createNowPlayingLyricsDocs({
    song: () => song,
    ai,
    api: {
      fetchTrackLyrics,
      lastFetchedTrackLyrics: opts.remembered,
      recheckSongLyrics: vi.fn(),
      verifyLyricsTiming: vi.fn(),
      ...opts.docApi
    }
  });
  /** The child LyricsPanels' effects, then TrackPanel's, in the order Svelte runs them. */
  const songChanged = (next: ApiSong) => {
    song = next;
    lrclibDoc.syncToSong();
    lrclibDoc.ensureLoaded();
    aiDoc.syncToSong();
    ai.syncToSong();
    lrclibDoc.syncToSong();
    lrclibDoc.ensureLoaded();
    aiDoc.syncToSong();
  };
  /** The same effects with TrackPanel's first, as when nothing else is mounted yet. */
  const openParentFirst = () => {
    ai.syncToSong();
    lrclibDoc.syncToSong();
    lrclibDoc.ensureLoaded();
    aiDoc.syncToSong();
  };
  /** A library refresh changed the row of the song on screen. */
  const rowChanged = (next: ApiSong, order: Order) => {
    song = next;
    if (order === 'child first') rerun();
    ai.syncToSong();
    rerun();
  };
  /** Effects whose inputs changed when an answer landed. */
  const rerun = () => {
    lrclibDoc.syncToSong();
    lrclibDoc.ensureLoaded();
    aiDoc.syncToSong();
  };
  return {
    ai,
    lrclibDoc,
    aiDoc,
    fetchTrackLyrics,
    songChanged,
    rowChanged,
    rerun,
    open: (order: Order) => (order === 'child first' ? songChanged(song) : openParentFirst())
  };
}

describe('createNowPlayingLyricsDocs', () => {
  it("shows each song's own LRCLIB lyrics when skipping, never the previous song's", async () => {
    const synced: Record<number, string | undefined> = {
      1: '[00:01.00] song one',
      2: '[00:01.00] song two',
      3: undefined,
      4: '[00:01.00] song four'
    };
    const { lrclibDoc, songChanged, rerun, open } = setup({
      fetch: async (id) => ({
        id,
        lyricsStatus: synced[id] ? 'Fetched' : 'NotFound',
        synced: synced[id]
      })
    });
    open('child first');
    await flushMicrotasks();
    expect(lrclibDoc.synced).toBe(synced[1]);
    for (const id of [2, 3, 4]) {
      songChanged(flagsOnly(id));
      await flushMicrotasks();
      rerun();
      await flushMicrotasks();
      expect(lrclibDoc.synced).toBe(synced[id]);
    }
  });

  it("never puts the previous song's transcript under the next song, even one that looks the same", async () => {
    // Same timestamp and same text lengths: the AI document's key would not tell them apart.
    const transcript = (id: number): TrackLyricsResponse => ({
      id,
      lyricsStatus: 'Fetched',
      synced: '[00:01.00] official',
      transcribedSynced: id === 1 ? '[00:01.00] aaaa' : '[00:01.00] bbbb',
      transcribedAtUtc: '2026-01-01T00:00:00Z',
      preferredLyricsSource: 'Transcribed'
    });
    const { ai, aiDoc, songChanged, open } = setup({
      fetch: async (id) => transcript(id),
      remembered: (id) => (id === 2 ? transcript(2) : undefined)
    });
    open('child first');
    await flushMicrotasks();
    open('child first');
    expect(aiDoc.synced).toBe('[00:01.00] aaaa');
    songChanged(flagsOnly(2));
    expect(ai.showAiInViewer).toBe(true);
    expect(aiDoc.synced).toBe('[00:01.00] bbbb');
  });

  it.each(orders)(
    'carries the fresh answer’s source and timing verdict after a remembered one (%s)',
    async (order) => {
      const answer: TrackLyricsResponse = {
        id: 1,
        lyricsStatus: 'Fetched',
        synced: '[00:01.00] words',
        lyricsOrigin: 'Genius',
        geniusSongId: 42,
        lyricsSyncStatus: 'Suspect',
        lyricsSyncIssue: 'Lines run 4s early.'
      };
      const { lrclibDoc, open } = setup({
        fetch: async () => answer,
        remembered: () => ({ ...answer, lyricsSyncStatus: null, lyricsSyncIssue: null })
      });
      open(order);
      expect(lrclibDoc.synced).toBe('[00:01.00] words');
      await flushMicrotasks();
      expect(lrclibDoc.origin).toBe('genius');
      expect(lrclibDoc.geniusSongId).toBe(42);
      expect(lrclibDoc.syncStatus).toBe('Suspect');
      expect(lrclibDoc.syncIssue).toBe('Lines run 4s early.');
    }
  );

  it.each(orders)('drops remembered lyrics once the fresh fetch is refused (%s)', async (order) => {
    const { lrclibDoc, open } = setup({
      fetch: async () => {
        throw Object.assign(new Error('gone'), { status: 404 });
      },
      remembered: (id) => ({ id, lyricsStatus: 'Fetched', synced: '[00:01.00] remembered' })
    });
    open(order);
    expect(lrclibDoc.synced).toBe('[00:01.00] remembered');
    await flushMicrotasks();
    expect(lrclibDoc.synced).toBeUndefined();
  });

  it.each(orders)(
    'drops the lyrics once a refresh of the same song is refused (%s)',
    async (order) => {
      let refused = false;
      const { lrclibDoc, rowChanged, rerun, open } = setup({
        fetch: async (id) => {
          if (refused) throw Object.assign(new Error('forbidden'), { status: 403 });
          return { id, lyricsStatus: 'Fetched', synced: '[00:01.00] words' };
        }
      });
      open(order);
      await flushMicrotasks();
      rerun();
      expect(lrclibDoc.synced).toBe('[00:01.00] words');

      refused = true;
      rowChanged({ ...flagsOnly(1), hasPlainLyrics: true }, order);
      await flushMicrotasks();
      rerun();
      await flushMicrotasks();
      expect(lrclibDoc.synced).toBeUndefined();
    }
  );

  it.each(orders)(
    'loads a shared song’s words though its row says it has none (%s)',
    async (order) => {
      // A guest's answer carries the words they are shown, and no lyrics status.
      const { lrclibDoc, rerun, open } = setup({
        song: { id: 1, fileName: 'track-1.flac', title: 'Track 1' } as ApiSong,
        fetch: async (id) => ({ id, synced: '[00:01.00] shared words' })
      });
      open(order);
      await flushMicrotasks();
      rerun();
      await flushMicrotasks();
      expect(lrclibDoc.hasAny).toBe(true);
      expect(lrclibDoc.synced).toBe('[00:01.00] shared words');
    }
  );

  it.each(orders)(
    'drops the lyrics when any lyric flag change is refused, the AI ones too (%s)',
    async (order) => {
      let refused = false;
      const { lrclibDoc, rowChanged, rerun, open } = setup({
        fetch: async (id) => {
          if (refused) throw Object.assign(new Error('forbidden'), { status: 403 });
          return {
            id,
            lyricsStatus: 'Fetched',
            synced: '[00:01.00] words',
            lyricsOrigin: 'Genius',
            lyricsSyncStatus: 'Suspect'
          };
        }
      });
      open(order);
      await flushMicrotasks();
      rerun();
      expect(lrclibDoc.origin).toBe('genius');

      refused = true;
      rowChanged({ ...flagsOnly(1), hasTranscribedLyrics: true }, order);
      await flushMicrotasks();
      rerun();
      await flushMicrotasks();
      expect(lrclibDoc.synced).toBeUndefined();
      expect(lrclibDoc.origin).toBe('lrclib');
      expect(lrclibDoc.syncStatus).toBeNull();
    }
  );

  const unavailable = () => Object.assign(new Error('unavailable'), { status: 503 });

  it.each(orders)(
    'offers Retry when the load fails behind a remembered answer with no words, and retries it (%s)',
    async (order) => {
      let down = true;
      const { ai, lrclibDoc, rerun, open } = setup({
        remembered: (id) => ({ id, lyricsStatus: 'NotFound' }),
        fetch: async (id) => {
          if (down) throw unavailable();
          return { id, lyricsStatus: 'Fetched', synced: '[00:01.00] back' };
        }
      });
      open(order);
      await flushMicrotasks();
      rerun();
      expect(lrclibDoc.loadState).toBe('error');

      down = false;
      lrclibDoc.retry();
      rerun();
      await flushMicrotasks();
      rerun();
      expect(lrclibDoc.synced).toBe('[00:01.00] back');
      expect(lrclibDoc.loadState).toBe('idle');
      expect(ai.lyricsSettled).toBe(true);
    }
  );

  it.each(orders)(
    'settles on an empty answer after Retry, without asking again and again (%s)',
    async (order) => {
      let down = true;
      const { ai, lrclibDoc, fetchTrackLyrics, rerun, open } = setup({
        fetch: async (id) => {
          if (down) throw unavailable();
          return { id, lyricsStatus: 'NotFound' };
        }
      });
      open(order);
      await flushMicrotasks();
      rerun();
      expect(lrclibDoc.loadState).toBe('error');

      down = false;
      lrclibDoc.retry();
      for (let i = 0; i < 5; i++) {
        rerun();
        await flushMicrotasks();
      }
      const calls = fetchTrackLyrics.mock.calls.length;
      rerun();
      await flushMicrotasks();
      expect(fetchTrackLyrics.mock.calls.length).toBe(calls);
      expect(lrclibDoc.loadState).toBe('idle');
      expect(lrclibDoc.hasAny).toBe(false);
      expect(ai.lyricsSettled).toBe(true);
    }
  );

  it.each(orders)('offers Retry for a song whose row names no lyrics (%s)', async (order) => {
    const { lrclibDoc, rerun, open } = setup({
      song: { id: 1, fileName: 'track-1.flac', title: 'Track 1' } as ApiSong,
      fetch: async () => {
        throw unavailable();
      }
    });
    open(order);
    await flushMicrotasks();
    rerun();
    expect(lrclibDoc.loadState).toBe('error');
  });

  it('keeps what a re-check and a timing check wrote over the answer they replaced', async () => {
    let text = '[00:01.00] before';
    const { ai, lrclibDoc, rerun, open } = setup({
      fetch: async (id) => ({ id, lyricsStatus: 'Fetched', synced: text }),
      docApi: {
        recheckSongLyrics: vi.fn(async (id: number) => ({
          id,
          updated: true,
          lyricsStatus: 'Fetched',
          hasSyncedLyrics: true,
          hasPlainLyrics: false
        })),
        verifyLyricsTiming: vi.fn(async (id: number) => ({
          id,
          lyricsSyncStatus: 'Ok' as const,
          repaired: false,
          usedAi: false
        }))
      }
    });
    open('child first');
    await flushMicrotasks();
    rerun();
    expect(lrclibDoc.synced).toBe('[00:01.00] before');

    text = '[00:01.00] after the re-check';
    await lrclibDoc.recheck();
    await lrclibDoc.verifyTiming();
    rerun();
    expect(ai.lyricsAnswer?.synced).toBe('[00:01.00] before');
    expect(lrclibDoc.synced).toBe('[00:01.00] after the re-check');
    expect(lrclibDoc.syncStatus).toBe('Ok');
  });
});

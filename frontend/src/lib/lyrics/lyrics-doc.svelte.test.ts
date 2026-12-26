import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '#lib/api-client.ts';
import { createLyricsDoc, type LyricsDocApi } from './lyrics-doc.svelte';
import type { LyricsStatus } from '#lib/types.ts';

/**
 * The lyrics document moved out of LyricsPanel so Now Playing's ⋯ menu and lyrics status row can
 * drive "Search for lyrics again" / "Check the timing" with no panel mounted. What is pinned here is
 * what used to be implicit in the panel: the reset is keyed on the song (not on the text props),
 * a document that was handed its text keeps it, and a result that lands after the song
 * changed is dropped instead of painted onto the next one.
 */

type Input = {
  songId: number | null;
  synced?: string;
  plain?: string;
  hasSynced?: boolean;
  hasPlain?: boolean;
  status?: LyricsStatus;
};

const lrc = '[00:01.00] one\n[00:02.00] two';

function stubApi(over: Partial<LyricsDocApi> = {}): LyricsDocApi {
  return {
    fetchTrackLyrics: vi.fn(async (id: number) => ({
      id,
      lyricsStatus: 'Fetched',
      synced: lrc,
      plain: 'one\ntwo',
      lyricsSyncStatus: 'Suspect' as const,
      lyricsSyncIssue: 'Lines run 4s early.'
    })),
    recheckSongLyrics: vi.fn(async (id: number) => ({
      id,
      updated: false,
      lyricsStatus: 'NotFound',
      hasSyncedLyrics: false,
      hasPlainLyrics: false
    })),
    verifyLyricsTiming: vi.fn(async (id: number) => ({
      id,
      lyricsSyncStatus: 'Ok' as const
    })),
    ...over
  } as LyricsDocApi;
}

function setup(initial: Input, opts: { api?: Partial<LyricsDocApi> } = {}) {
  let input = $state<Input>(initial);
  const api = stubApi(opts.api);
  const doc = createLyricsDoc({
    songId: () => input.songId,
    synced: () => input.synced,
    plain: () => input.plain,
    hasSynced: () => input.hasSynced,
    hasPlain: () => input.hasPlain,
    status: () => input.status,
    api
  });
  // The owner's effects, played by hand.
  const drive = () => {
    doc.syncToSong();
  };
  return {
    doc,
    api,
    drive,
    set(next: Input) {
      input = next;
    }
  };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

describe('createLyricsDoc', () => {
  it('uses handed-in text', () => {
    const { doc, api, drive } = setup({ songId: 7, synced: lrc, hasSynced: true });
    drive();
    expect(api.fetchTrackLyrics).not.toHaveBeenCalled();
    expect(doc.synced).toBe(lrc);
  });

  it('resets on a new song but keeps an in-place result for the same one', async () => {
    const { doc, drive, set } = setup({ songId: 1, plain: 'old', hasPlain: true });
    drive();
    await doc.verifyTiming();
    expect(doc.verifyMessage).toBe('The timing matches the audio.');
    // Same song, new props (an SSE refresh): nothing resets.
    set({ songId: 1, plain: 'refreshed', hasPlain: true });
    drive();
    expect(doc.plain).toBe('old');
    expect(doc.verifyMessage).not.toBeNull();
    // A different song starts clean.
    set({ songId: 2, plain: 'second', hasPlain: true });
    drive();
    expect(doc.plain).toBe('second');
    expect(doc.verifyMessage).toBeNull();
  });

  it('reports an unchanged lyrics re-check, and swaps the text in when there is news', async () => {
    const quiet = setup({ songId: 3, status: 'NotFound' });
    quiet.drive();
    const quietOutcome = await quiet.doc.recheck();
    expect(quietOutcome).toEqual({ status: 'unchanged' });
    expect(quiet.doc.recheckState).toBe('unchanged');
    expect(quiet.doc.recheckError).toBeNull();
    expect(quiet.doc.recheckRetryable).toBe(false);

    const news = setup(
      { songId: 3, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async (id: number) => ({
            id,
            updated: true,
            lyricsStatus: 'Fetched',
            hasSyncedLyrics: true,
            hasPlainLyrics: true
          }))
        }
      }
    );
    news.drive();
    const newsOutcome = await news.doc.recheck();
    expect(newsOutcome).toEqual({ status: 'updated' });
    expect(news.doc.recheckState).toBe('idle');
    expect(news.doc.recheckError).toBeNull();
    expect(news.doc.recheckRetryable).toBe(false);
    expect(news.doc.status).toBe('Fetched');
    expect(news.doc.synced).toBe(lrc);
  });

  it.each([
    [
      '404',
      3,
      (): never => {
        throw new ApiError('Song with id 3 not found.', null, 404);
      },
      'Song with id 3 not found.',
      false
    ],
    [
      '422',
      4,
      (): never => {
        throw new ApiError('Track is marked instrumental — LRCLIB has nothing to add.', null, 422);
      },
      'Track is marked instrumental — LRCLIB has nothing to add.',
      false
    ],
    [
      '403',
      5,
      (): never => {
        throw new ApiError('Admin access is required for this action.', 'admin_required', 403);
      },
      'Admin access is required for this action.',
      false
    ],
    [
      'network',
      3,
      (): never => {
        throw new TypeError('Failed to fetch');
      },
      'Could not search for lyrics right now.',
      true
    ],
    [
      '500',
      3,
      (): never => {
        throw new ApiError('HTTP 500 Internal Server Error', null, 500);
      },
      'Could not search for lyrics right now.',
      true
    ]
  ] as const)(
    'surfaces a recheck failure for %s',
    async (_name, songId, fail, message, retryable) => {
      const { doc, drive } = setup(
        { songId, status: 'NotFound' },
        {
          api: {
            recheckSongLyrics: vi.fn(async () => fail()) as LyricsDocApi['recheckSongLyrics']
          }
        }
      );
      drive();
      const outcome = await doc.recheck();
      expect(outcome).toEqual({ status: 'error', message, retryable });
      expect(doc.recheckState).toBe('error');
      expect(doc.recheckError).toBe(message);
      expect(doc.recheckRetryable).toBe(retryable);
    }
  );

  it('enters a retryable error state when fetchTrackLyrics fails after a successful server recheck', async () => {
    const { doc, drive } = setup(
      { songId: 6, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async (id: number) => ({
            id,
            updated: true,
            lyricsStatus: 'Fetched',
            hasSyncedLyrics: true,
            hasPlainLyrics: true
          })),
          fetchTrackLyrics: vi.fn(async () => {
            throw new TypeError('network dropped');
          }) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    const outcome = await doc.recheck();
    expect(outcome).toEqual({
      status: 'error',
      message: 'Lyrics were found, but they could not be loaded right now.',
      retryable: true
    });
    expect(doc.recheckState).toBe('error');
    expect(doc.recheckError).toMatch(/Lyrics were found/i);
    expect(doc.recheckRetryable).toBe(true);
  });

  it('discards stale recheck failures when switching tracks mid-request', async () => {
    let rejectRecheck: (err: unknown) => void = () => {};
    const { doc, drive, set } = setup(
      { songId: 1, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(
            () =>
              new Promise((_resolve, reject) => {
                rejectRecheck = reject;
              })
          ) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    drive();
    const pending = doc.recheck();
    expect(doc.recheckState).toBe('checking');
    await flush();

    set({ songId: 2, status: 'NotFound' });
    drive();
    expect(doc.recheckState).toBe('idle');
    expect(doc.recheckError).toBeNull();
    expect(doc.recheckRetryable).toBe(false);

    rejectRecheck(new ApiError('Server error', null, 500));
    const outcome = await pending;
    expect(outcome).toEqual({ status: 'skipped' });
    expect(doc.recheckState).toBe('idle');
    expect(doc.recheckError).toBeNull();
    expect(doc.recheckRetryable).toBe(false);
  });

  it('lets a caller that knows its own provenance outrank the song-level one', () => {
    const doc = createLyricsDoc({
      songId: () => 9,
      synced: () => undefined,
      plain: () => undefined,
      hasSynced: () => true,
      hasPlain: () => false,
      status: () => 'Fetched',
      provenance: () => 'Human',
      source: {
        answer: () => ({
          id: 9,
          lyricsStatus: 'Fetched',
          synced: lrc,
          lyricsProvenance: 'AiGenerated'
        }),
        load: () => 'done',
        retry: () => {}
      }
    });
    doc.syncToSong();
    // Now Playing's LRCLIB document is LRCLIB's, whatever the default source is.
    expect(doc.provenance).toBe('Human');
  });

  it('says what a timing check did', async () => {
    const repaired = setup(
      { songId: 4, synced: lrc, hasSynced: true },
      {
        api: {
          verifyLyricsTiming: vi.fn(async (id: number) => ({
            id,
            lyricsSyncStatus: 'Ok' as const,
            repaired: true,
            usedAi: false,
            lyricsSyncOffsetMs: -2000
          }))
        }
      }
    );
    repaired.drive();
    await repaired.doc.verifyTiming();
    expect(repaired.doc.verifyMessage).toBe('Timing repaired — every line moved 2s earlier.');

    const deferred = setup(
      { songId: 4, synced: lrc, hasSynced: true },
      {
        api: {
          verifyLyricsTiming: vi.fn(async (id: number) => ({
            id,
            lyricsSyncStatus: 'Suspect' as const,
            repaired: false,
            usedAi: false,
            deferred: true
          }))
        }
      }
    );
    deferred.drive();
    await deferred.doc.verifyTiming();
    expect(deferred.doc.verifyMessage).toMatch(/rate-limited/);
    expect(deferred.doc.syncStatus).toBe('Suspect');
  });

  it('never says the timing matches when only the free checks ran', async () => {
    const unheard = setup(
      { songId: 4, synced: lrc, hasSynced: true },
      {
        api: {
          verifyLyricsTiming: vi.fn(async (id: number) => ({
            id,
            lyricsSyncStatus: 'Plausible' as const,
            repaired: false,
            usedAi: false
          }))
        }
      }
    );
    unheard.drive();
    await unheard.doc.verifyTiming();
    expect(unheard.doc.syncStatus).toBe('Plausible');
    expect(unheard.doc.verifyMessage).not.toMatch(/matches/);
    expect(unheard.doc.verifyMessage).toMatch(/could not listen/);
  });
});

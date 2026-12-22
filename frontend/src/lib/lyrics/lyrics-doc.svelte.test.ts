import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '#lib/api-client.ts';
import { createLyricsDoc, type LyricsDocApi } from './lyrics-doc.svelte';
import type { LyricsStatus } from '#lib/types.ts';

/**
 * The lyrics document moved out of LyricsPanel so Now Playing's ⋯ menu and lyrics status row can
 * drive "Search for lyrics again" / "Check the timing" with no panel mounted. What is pinned here is
 * what used to be implicit in the panel: the reset is keyed on the song (not on the text props),
 * a document that was handed its text never fetches, and a result that lands after the song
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

function setup(initial: Input, opts: { fetchable?: boolean; api?: Partial<LyricsDocApi> } = {}) {
  let input = $state<Input>(initial);
  const api = stubApi(opts.api);
  const doc = createLyricsDoc({
    songId: () => input.songId,
    synced: () => input.synced,
    plain: () => input.plain,
    hasSynced: () => input.hasSynced,
    hasPlain: () => input.hasPlain,
    status: () => input.status,
    fetchable: opts.fetchable,
    api
  });
  // The owner's effects, played by hand.
  const drive = () => {
    doc.syncToSong();
    doc.ensureLoaded();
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
  it('fetches the text when the flags say lyrics exist but none were handed in', async () => {
    const { doc, api, drive } = setup({ songId: 7, hasSynced: true, status: 'Fetched' });
    drive();
    expect(doc.loadState).toBe('loading');
    await flush();
    expect(api.fetchTrackLyrics).toHaveBeenCalledWith(7);
    expect(doc.synced).toBe(lrc);
    expect(doc.syncStatus).toBe('Suspect');
    expect(doc.syncIssue).toBe('Lines run 4s early.');
    expect(doc.canToggleSynced).toBe(true);
  });

  it('uses handed-in text without fetching', () => {
    const { doc, api, drive } = setup({ songId: 7, synced: lrc, hasSynced: true });
    drive();
    expect(api.fetchTrackLyrics).not.toHaveBeenCalled();
    expect(doc.synced).toBe(lrc);
  });

  it('never fetches a document that is not fetchable (an AI transcription)', () => {
    const { api, drive } = setup({ songId: 7, hasSynced: true }, { fetchable: false });
    drive();
    expect(api.fetchTrackLyrics).not.toHaveBeenCalled();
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

  it('shows a remembered answer at once, then the fresh one', async () => {
    const { doc, api, drive } = setup(
      { songId: 7, hasSynced: true, status: 'Fetched' },
      {
        api: {
          lastFetchedTrackLyrics: () => ({
            id: 7,
            lyricsStatus: 'Fetched',
            synced: '[00:01.00] old'
          })
        }
      }
    );
    drive();
    expect(doc.loadState).toBe('idle');
    expect(doc.synced).toBe('[00:01.00] old');
    await flush();
    expect(api.fetchTrackLyrics).toHaveBeenCalledWith(7);
    expect(doc.synced).toBe(lrc);
  });

  it('keeps a remembered answer when the fresh fetch fails', async () => {
    const { doc, drive } = setup(
      { songId: 7, hasSynced: true },
      {
        api: {
          lastFetchedTrackLyrics: () => ({ id: 7, lyricsStatus: 'Fetched', synced: lrc }),
          fetchTrackLyrics: vi.fn(async () => {
            throw new Error('offline');
          }) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    await flush();
    expect(doc.loadState).toBe('idle');
    expect(doc.synced).toBe(lrc);
  });

  it('drops a remembered answer when the fresh fetch is refused', async () => {
    const { doc, drive } = setup(
      { songId: 7, hasSynced: true },
      {
        api: {
          lastFetchedTrackLyrics: () => ({
            id: 7,
            lyricsStatus: 'Fetched',
            synced: lrc,
            lyricsOrigin: 'Genius',
            geniusSongId: 42,
            lyricsSyncStatus: 'Suspect',
            lyricsSyncIssue: 'Lines run 4s early.'
          }),
          fetchTrackLyrics: vi.fn(async () => {
            throw Object.assign(new Error('Not found'), { status: 404 });
          }) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    expect(doc.synced).toBe(lrc);
    expect(doc.origin).toBe('genius');
    await flush();
    expect(doc.loadState).toBe('error');
    expect(doc.synced).toBeUndefined();
    // Nothing the remembered answer said about those lyrics stands either.
    expect(doc.origin).toBe('lrclib');
    expect(doc.geniusSongId).toBeNull();
    expect(doc.syncStatus).toBeNull();
    expect(doc.syncIssue).toBeNull();
  });

  it('loads, and can fail, past a remembered answer with no words in it', async () => {
    const { doc, drive } = setup(
      { songId: 7, hasSynced: true },
      {
        api: {
          lastFetchedTrackLyrics: () => ({ id: 7, lyricsStatus: 'NotFound' }),
          fetchTrackLyrics: vi.fn(async () => {
            throw Object.assign(new Error('Unavailable'), { status: 503 });
          }) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    expect(doc.loadState).toBe('loading');
    await flush();
    expect(doc.loadState).toBe('error');
  });

  it('keeps a timing repair when an older load lands after it', async () => {
    let answerOld: (v: unknown) => void = () => {};
    let calls = 0;
    const { doc, drive } = setup(
      { songId: 7, hasSynced: true },
      {
        api: {
          lastFetchedTrackLyrics: () => ({
            id: 7,
            lyricsStatus: 'Fetched',
            synced: '[00:01.00] x'
          }),
          fetchTrackLyrics: vi.fn(() => {
            calls += 1;
            return calls === 1
              ? new Promise((resolve) => (answerOld = resolve))
              : Promise.resolve({ id: 7, lyricsStatus: 'Fetched', synced: '[00:05.00] x' });
          }) as LyricsDocApi['fetchTrackLyrics'],
          verifyLyricsTiming: vi.fn(async (id: number) => ({
            id,
            lyricsSyncStatus: 'Ok' as const,
            repaired: true,
            usedAi: false,
            lyricsSyncOffsetMs: 4000
          }))
        }
      }
    );
    drive();
    await doc.verifyTiming();
    expect(doc.synced).toBe('[00:05.00] x');
    answerOld({ id: 7, lyricsStatus: 'Fetched', synced: '[00:01.00] x' });
    await flush();
    expect(doc.synced).toBe('[00:05.00] x');
  });

  it('drops a load that lands after the song changed', async () => {
    let resolveFetch: (v: unknown) => void = () => {};
    const { doc, drive, set } = setup(
      { songId: 1, hasSynced: true },
      {
        api: {
          fetchTrackLyrics: vi.fn(
            () => new Promise((resolve) => (resolveFetch = resolve))
          ) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    set({ songId: 2, plain: 'second', hasPlain: true });
    drive();
    resolveFetch({ id: 1, synced: lrc });
    await flush();
    expect(doc.synced).toBeUndefined();
    expect(doc.plain).toBe('second');
  });

  it('keeps the newest load when an older one for the same song lands after it', async () => {
    // Song 1, then 2, then 1 again: two loads for song 1 are in flight (nothing collapsed them).
    const answers: ((v: unknown) => void)[] = [];
    const { doc, drive, set } = setup(
      { songId: 1, hasSynced: true },
      {
        api: {
          fetchTrackLyrics: vi.fn(
            () => new Promise((resolve) => answers.push(resolve))
          ) as LyricsDocApi['fetchTrackLyrics']
        }
      }
    );
    drive();
    set({ songId: 2, plain: 'second', hasPlain: true });
    drive();
    set({ songId: 1, hasSynced: true });
    drive();
    expect(answers).toHaveLength(2);
    answers[1]({ id: 1, lyricsStatus: 'Fetched', synced: '[00:01.00] newer' });
    await flush();
    answers[0]({ id: 1, lyricsStatus: 'Fetched', synced: '[00:01.00] older' });
    await flush();
    expect(doc.synced).toBe('[00:01.00] newer');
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

  it('surfaces non-retryable backend reasons for 404, 422, and permission ApiError rejections', async () => {
    const notFoundMsg = 'Song with id 3 not found.';
    const notFound = setup(
      { songId: 3, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError(notFoundMsg, null, 404);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    notFound.drive();
    const notFoundOutcome = await notFound.doc.recheck();
    expect(notFoundOutcome).toEqual({
      status: 'error',
      message: notFoundMsg,
      retryable: false
    });
    expect(notFound.doc.recheckState).toBe('error');
    expect(notFound.doc.recheckError).toBe(notFoundMsg);
    expect(notFound.doc.recheckRetryable).toBe(false);

    const unprocessableMsg = 'Track is marked instrumental — LRCLIB has nothing to add.';
    const unprocessable = setup(
      { songId: 4, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError(unprocessableMsg, null, 422);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    unprocessable.drive();
    const unprocessableOutcome = await unprocessable.doc.recheck();
    expect(unprocessableOutcome).toEqual({
      status: 'error',
      message: unprocessableMsg,
      retryable: false
    });
    expect(unprocessable.doc.recheckState).toBe('error');
    expect(unprocessable.doc.recheckError).toBe(unprocessableMsg);
    expect(unprocessable.doc.recheckRetryable).toBe(false);

    const forbiddenMsg = 'Admin access is required for this action.';
    const forbidden = setup(
      { songId: 5, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError(forbiddenMsg, 'admin_required', 403);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    forbidden.drive();
    const forbiddenOutcome = await forbidden.doc.recheck();
    expect(forbiddenOutcome).toEqual({
      status: 'error',
      message: forbiddenMsg,
      retryable: false
    });
    expect(forbidden.doc.recheckState).toBe('error');
    expect(forbidden.doc.recheckError).toBe(forbiddenMsg);
    expect(forbidden.doc.recheckRetryable).toBe(false);
  });

  it('returns a retryable user-safe error for network and 5xx recheck failures', async () => {
    const network = setup(
      { songId: 3, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new TypeError('Failed to fetch');
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    network.drive();
    const networkOutcome = await network.doc.recheck();
    expect(networkOutcome).toEqual({
      status: 'error',
      message: 'Could not search for lyrics right now.',
      retryable: true
    });
    expect(network.doc.recheckState).toBe('error');
    expect(network.doc.recheckError).toBe('Could not search for lyrics right now.');
    expect(network.doc.recheckRetryable).toBe(true);

    const server = setup(
      { songId: 3, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError('HTTP 500 Internal Server Error', null, 500);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    server.drive();
    const serverOutcome = await server.doc.recheck();
    expect(serverOutcome).toEqual({
      status: 'error',
      message: 'Could not search for lyrics right now.',
      retryable: true
    });
    expect(server.doc.recheckState).toBe('error');
    expect(server.doc.recheckError).not.toContain('500');
    expect(server.doc.recheckRetryable).toBe(true);
  });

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

  it('clears recheck error state at the start of a retry and on song change', async () => {
    let resolveRetry: (v: {
      id: number;
      updated: boolean;
      lyricsStatus: string;
      hasSyncedLyrics: boolean;
      hasPlainLyrics: boolean;
    }) => void = () => {};
    let attempt = 0;
    const { doc, drive } = setup(
      { songId: 8, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(() => {
            attempt += 1;
            if (attempt === 1) {
              return Promise.reject(new ApiError('Unavailable', null, 503));
            }
            return new Promise((resolve) => {
              resolveRetry = resolve;
            });
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    drive();
    const first = await doc.recheck();
    expect(first.status).toBe('error');
    expect(doc.recheckState).toBe('error');
    expect(doc.recheckError).not.toBeNull();
    expect(doc.recheckRetryable).toBe(true);

    // Starting a retry immediately clears the prior error while checking.
    const retryPromise = doc.recheck();
    expect(doc.recheckState).toBe('checking');
    expect(doc.recheckError).toBeNull();
    expect(doc.recheckRetryable).toBe(false);
    await flush();

    resolveRetry({
      id: 8,
      updated: false,
      lyricsStatus: 'NotFound',
      hasSyncedLyrics: false,
      hasPlainLyrics: false
    });
    expect(await retryPromise).toEqual({ status: 'unchanged' });

    // Switching songs also clears error state.
    const failing = setup(
      { songId: 10, status: 'NotFound' },
      {
        api: {
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError('Track already has synced lyrics.', null, 422);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      }
    );
    failing.drive();
    await failing.doc.recheck();
    expect(failing.doc.recheckState).toBe('error');
    expect(failing.doc.recheckError).toBe('Track already has synced lyrics.');

    failing.set({ songId: 11, status: 'NotFound' });
    failing.drive();
    expect(failing.doc.recheckState).toBe('idle');
    expect(failing.doc.recheckError).toBeNull();
    expect(failing.doc.recheckRetryable).toBe(false);
  });

  it('lets a caller that knows its own provenance outrank the song-level one', async () => {
    const api = stubApi({
      fetchTrackLyrics: vi.fn(async (id: number) => ({
        id,
        lyricsStatus: 'Fetched',
        synced: lrc,
        lyricsProvenance: 'AiGenerated' as const
      }))
    });
    const make = (trust: boolean) =>
      createLyricsDoc({
        songId: () => 9,
        synced: () => undefined,
        plain: () => undefined,
        hasSynced: () => true,
        hasPlain: () => false,
        status: () => 'Fetched',
        provenance: () => 'Human',
        trustProvidedProvenance: trust,
        api
      });
    const panel = make(false);
    const nowPlaying = make(true);
    for (const doc of [panel, nowPlaying]) {
      doc.syncToSong();
      doc.ensureLoaded();
    }
    await flush();
    // The panel's own fetch wins by default (the share page relies on it)…
    expect(panel.provenance).toBe('AiGenerated');
    // …but Now Playing's LRCLIB document is LRCLIB's, whatever the default source is.
    expect(nowPlaying.provenance).toBe('Human');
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

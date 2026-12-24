import * as fc from 'fast-check';
import { afterEach, describe, expect, it, vi } from 'vitest';

import {
  ApiError,
  electFolderCovers,
  fetchAlbums,
  fetchTrackLyrics,
  getSongVideoInfo,
  getSongVideoInfoUntilSettled,
  lastFetchedTrackLyrics,
  openProgressStream,
  songAddedIso,
  songLikedTime,
  sortAlbumsByRecency,
  transcribeSongLyrics,
  type AlbumSummary,
  type ApiSong
} from './api-client.ts';

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const instant = fc.integer({ min: 946_684_800_000, max: 1_900_000_000_000 });
const iso = instant.map((ms) => new Date(ms).toISOString());

describe('one cover per album folder (e0e6f0be)', () => {
  const FOLDERS = ['A/2001 - One', 'A/2002 - Two', 'B/1999 - Three', 'C/2010 - Four'];
  const library = fc
    .array(
      fc.record({
        folder: fc.constantFrom(...FOLDERS),
        isBuilt: fc.boolean(),
        hasCoverArt: fc.boolean(),
        hasMusicVideo: fc.boolean(),
        unreleased: fc.boolean(),
        shared: fc.boolean(),
        deleted: fc.boolean()
      }),
      { maxLength: 30 }
    )
    .map((rows) =>
      rows.map(
        (row, id) =>
          ({
            id: id + 1,
            sourcePath: `/source/${id + 1}.flac`,
            destinationPath: `/library/${row.folder}/${id + 1}.flac`,
            fileName: `${id + 1}.flac`,
            fileSizeBytes: 1,
            isBuilt: row.isBuilt,
            hasCoverArt: row.hasCoverArt,
            hasMusicVideo: row.hasMusicVideo,
            releaseClassification: row.unreleased ? 'Unreleased' : 'Released',
            sharedByUserId: row.shared ? 'grantor' : null,
            deletedAtUtc: row.deleted ? '2026-01-01T00:00:00Z' : null
          }) as ApiSong
      )
    );

  const folderOf = (song: ApiSong) =>
    song.destinationPath!.slice(0, song.destinationPath!.lastIndexOf('/'));
  const eligible = (song: ApiSong) =>
    song.isBuilt === true && !song.sharedByUserId && !song.deletedAtUtc;

  it('a folder whose tracks all carry art loads one picture: its first track without a video', async () => {
    await fc.assert(
      fc.property(library, (songs) => {
        const covers = electFolderCovers(songs);
        for (const folder of FOLDERS) {
          const tracks = songs.filter((s) => eligible(s) && folderOf(s) === `/library/${folder}`);
          const standIn = tracks.find((s) => !s.hasMusicVideo);
          const shares =
            standIn !== undefined &&
            tracks.every((s) => s.hasCoverArt) &&
            tracks.some((s) => s.releaseClassification !== 'Unreleased');
          for (const track of tracks) {
            const expected = shares && track !== standIn ? standIn.id : undefined;
            expect(covers.get(track.id)).toBe(expected);
          }
        }
      })
    );
  });

  it('a row borrows only from a track of its own folder, never a shared, unbuilt or deleted one', async () => {
    await fc.assert(
      fc.property(library, (songs) => {
        const byId = new Map(songs.map((s) => [s.id, s]));
        for (const [id, standInId] of electFolderCovers(songs)) {
          const row = byId.get(id)!;
          const standIn = byId.get(standInId)!;
          expect(eligible(row) && eligible(standIn)).toBe(true);
          expect(folderOf(standIn)).toBe(folderOf(row));
          expect(standIn.hasCoverArt && !standIn.hasMusicVideo).toBe(true);
        }
      })
    );
  });
});

describe('when a song was added and liked (#384)', () => {
  const dates = fc.record({
    likedAtUtc: fc.option(iso, { nil: null }),
    spotifyLikedAtUtc: fc.option(iso, { nil: null }),
    spotifyAddedAtUtc: fc.option(iso, { nil: null }),
    acquiredAtUtc: fc.option(iso, { nil: null })
  });
  const ms = (value: string | null) => (value ? Date.parse(value) : Number.POSITIVE_INFINITY);

  it('a liked song is liked at the earlier of its like and its Spotify save; an unliked one never is', async () => {
    await fc.assert(
      fc.property(dates, (d) => {
        const liked = songLikedTime(d as ApiSong);
        const saved = d.spotifyLikedAtUtc ?? d.spotifyAddedAtUtc;
        if (d.likedAtUtc === null) expect(liked).toBe(0);
        else expect(liked).toBe(Math.min(ms(d.likedAtUtc), ms(saved)));
      })
    );
  });

  it('a song is added at the earlier of its acquisition and its Spotify save', async () => {
    await fc.assert(
      fc.property(dates, (d) => {
        const added = songAddedIso(d as ApiSong);
        const earliest = Math.min(ms(d.acquiredAtUtc), ms(d.spotifyAddedAtUtc));
        expect(added === null ? Number.POSITIVE_INFINITY : Date.parse(added)).toBe(earliest);
      })
    );
  });
});

describe('Recently added (#78)', () => {
  it('orders albums by when they were added, newest first, whatever their track ids', async () => {
    const album = fc.record({
      addedAtUtc: fc.option(iso, { nil: null }),
      firstTrackId: fc.integer({ min: 1, max: 100_000 }),
      tracks: fc.integer({ min: 1, max: 30 }),
      title: fc.stringMatching(/^[A-Z][a-z]{0,6}$/)
    });
    await fc.assert(
      fc.property(fc.array(album, { maxLength: 20 }), (rows) => {
        const albums = rows.map(
          (row) =>
            ({
              key: row.title,
              title: row.title,
              artist: 'Artist',
              addedAtUtc: row.addedAtUtc,
              trackIds: Array.from({ length: row.tracks }, (_, i) => row.firstTrackId + i),
              songs: []
            }) as unknown as AlbumSummary
        );
        const sorted = sortAlbumsByRecency(albums);
        expect(new Set(sorted)).toEqual(new Set(albums));
        const added = sorted.map((a) => (a.addedAtUtc ? Date.parse(a.addedAtUtc) : 0));
        for (let i = 1; i < added.length; i++) expect(added[i]).toBeLessThanOrEqual(added[i - 1]);
      })
    );
  });
});

describe('API error messages (#302)', () => {
  it('an error answer carrying only a code reads as words, never as raw JSON', async () => {
    const code = fc
      .array(fc.stringMatching(/^[a-z]{1,8}$/), { minLength: 1, maxLength: 3 })
      .map((words) => words.join('_'));
    await fc.assert(
      fc.asyncProperty(code, fc.integer({ min: 400, max: 599 }), async (error, status) => {
        vi.stubGlobal(
          'fetch',
          vi.fn(async () => Response.json({ error }, { status }))
        );
        let thrown: unknown = null;
        try {
          await fetchAlbums();
        } catch (err) {
          thrown = err;
        }
        expect(thrown).toBeInstanceOf(ApiError);
        expect((thrown as ApiError).code).toBe(error);
        expect((thrown as ApiError).message).not.toMatch(/[{}"_]/);
      })
    );
  });
});

describe('music video info (#408)', () => {
  const INFO = { status: 'Ready', offsetSeconds: 0 };
  const transient = fc.oneof(fc.integer({ min: 500, max: 599 }), fc.constant('network' as const));

  function stubAnswers(answers: (number | 'network' | 'ok')[]) {
    let call = 0;
    const fetchMock = vi.fn(async () => {
      const answer = answers[Math.min(call++, answers.length - 1)];
      if (answer === 'network') throw new TypeError('fetch failed');
      if (answer === 'ok') return Response.json(INFO);
      return Response.json({ message: 'down' }, { status: answer });
    });
    vi.stubGlobal('fetch', fetchMock);
    return fetchMock;
  }

  /** Moves the clock on until `promise` settles, as the retries' waits elapse. */
  async function settle<T>(promise: Promise<T>, stepMs: number): Promise<T> {
    const state = { done: false };
    const result = promise.finally(() => {
      state.done = true;
    });
    for (let i = 0; i < 50 && !state.done; i++) await vi.advanceTimersByTimeAsync(stepMs);
    return result;
  }

  it('one or two dropped answers in a row still bring the info back', async () => {
    await fc.assert(
      fc.asyncProperty(fc.array(transient, { maxLength: 2 }), async (failures) => {
        vi.useFakeTimers();
        try {
          stubAnswers([...failures, 'ok']);
          await expect(settle(getSongVideoInfo(7), 1000)).resolves.toEqual(INFO);
        } finally {
          vi.useRealTimers();
        }
      }),
      { numRuns: 30 }
    );
  });

  it('on mount, any run of dropped answers is waited out until a definitive one', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.array(transient, { maxLength: 8 }),
        fc.constantFrom('ok' as const, 404),
        async (failures, last) => {
          vi.useFakeTimers();
          try {
            stubAnswers([...failures, last]);
            const info = getSongVideoInfoUntilSettled(7, { signal: new AbortController().signal });
            await expect(settle(info, 5000)).resolves.toEqual(last === 'ok' ? INFO : null);
          } finally {
            vi.useRealTimers();
          }
        }
      ),
      { numRuns: 30 }
    );
  });
});

describe('progress stream (#225)', () => {
  class FakeEventSource {
    static last: FakeEventSource | null = null;
    onmessage: ((event: { data: string }) => void) | null = null;
    onerror: (() => void) | null = null;
    closed = 0;
    constructor() {
      FakeEventSource.last = this;
    }
    close() {
      this.closed++;
    }
  }

  it('closes after three malformed snapshots in a row, and only then', async () => {
    const message = fc.oneof(
      fc
        .integer({ min: 0, max: 5000 })
        .map((built) => ({ ok: true, data: JSON.stringify({ built }) })),
      fc.constantFrom('{', 'not json', '', '{"built":').map((data) => ({ ok: false, data }))
    );
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {});
    try {
      await fc.assert(
        fc.property(fc.array(message, { maxLength: 20 }), (messages) => {
          vi.stubGlobal('EventSource', FakeEventSource);
          const seen: unknown[] = [];
          let closes = 0;
          openProgressStream(
            (snapshot) => seen.push(snapshot),
            () => closes++
          );
          const es = FakeEventSource.last!;

          let badRun = 0;
          let shouldClose = false;
          const delivered: unknown[] = [];
          for (const m of messages) {
            es.onmessage!({ data: m.data });
            if (m.ok) {
              badRun = 0;
              delivered.push(JSON.parse(m.data));
            } else if (++badRun === 3) {
              shouldClose = true;
              break;
            }
          }
          expect(seen).toEqual(delivered);
          expect(closes).toBe(shouldClose ? 1 : 0);
          expect(es.closed).toBe(shouldClose ? 1 : 0);
        })
      );
    } finally {
      warn.mockRestore();
    }
  });
});

type Transient = { status: number } | 'network';

const transient = fc.oneof(
  fc.constantFrom(500, 502, 503, 504, 429).map((status): Transient => ({ status })),
  fc.constant<Transient>('network')
);

const info = { status: 'Ready', fetchedAtUtc: '2026-01-01T00:00:00Z' };

describe('music video info (#416)', () => {
  it('settles only on info or a 404, however many transient failures come first', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.array(transient, { maxLength: 6 }),
        fc.boolean(),
        async (failures, attached) => {
          vi.useFakeTimers();
          let calls = 0;
          vi.stubGlobal(
            'fetch',
            vi.fn(async () => {
              const failure = failures[calls++];
              if (failure === 'network') throw new TypeError('Failed to fetch');
              if (failure) return new Response('gateway', { status: failure.status });
              return attached
                ? new Response(JSON.stringify(info), {
                    status: 200,
                    headers: { 'content-type': 'application/json' }
                  })
                : new Response('{}', {
                    status: 404,
                    headers: { 'content-type': 'application/json' }
                  });
            })
          );
          const onRetry = vi.fn();

          const settled = getSongVideoInfoUntilSettled(7, {
            signal: new AbortController().signal,
            onRetry
          });
          await vi.runAllTimersAsync();

          expect(await settled).toEqual(attached ? info : null);
          expect(calls).toBe(failures.length + 1);
          expect(onRetry).toHaveBeenCalledTimes(failures.length);
          vi.useRealTimers();
        }
      ),
      { numRuns: 50 }
    );
  });
});

describe('the remembered track lyrics (#738)', () => {
  type Answer = 'lyrics' | 'refused' | 'unavailable';
  const op = fc.oneof(
    fc.constant({ kind: 'read' as const }),
    fc.constant({ kind: 'write' as const }),
    fc.record({
      kind: fc.constant('answer' as const),
      pick: fc.nat(),
      answer: fc.constantFrom<Answer>('lyrics', 'refused', 'unavailable')
    })
  );
  const tick = () => new Promise((resolve) => setTimeout(resolve, 0));
  let nextTrack = 1;

  it('is always the newest answer read since the last write, and nothing after a refusal or a write', async () => {
    await fc.assert(
      fc.asyncProperty(fc.array(op, { minLength: 1, maxLength: 25 }), async (ops) => {
        const track = nextTrack++;
        const reads: { answer: (r: Response) => void; writesBefore: number; done: boolean }[] = [];
        let writes = 0;
        let inFlight: (typeof reads)[number] | null = null;
        let remembered: string | undefined;
        let served = 0;
        vi.stubGlobal(
          'fetch',
          vi.fn(async (url: string) => {
            if (url.includes('/lyrics/transcribe')) return Response.json({ id: track });
            return new Promise<Response>((answer) => {
              reads.push({ answer, writesBefore: writes, done: false });
            });
          })
        );

        for (const o of ops) {
          if (o.kind === 'read') {
            const before = reads.length;
            fetchTrackLyrics(track).catch(() => {});
            await tick();
            // A read while another is on its way shares it.
            expect(reads.length).toBe(inFlight === null ? before + 1 : before);
            inFlight ??= reads.at(-1)!;
          } else if (o.kind === 'write') {
            await transcribeSongLyrics(track);
            writes += 1;
            remembered = undefined;
            inFlight = null;
          } else {
            const open = reads.filter((r) => !r.done);
            if (open.length === 0) continue;
            const read = open[o.pick % open.length];
            read.done = true;
            const current = read.writesBefore === writes;
            if (o.answer === 'lyrics') {
              const synced = `[00:01.00] answer ${++served}`;
              read.answer(Response.json({ id: track, lyricsStatus: 'Fetched', synced }));
              if (current) remembered = synced;
            } else {
              const status = o.answer === 'refused' ? 404 : 503;
              read.answer(Response.json({ error: 'nope' }, { status }));
              if (current && o.answer === 'refused') remembered = undefined;
            }
            if (inFlight === read) inFlight = null;
            await tick();
          }
          expect(lastFetchedTrackLyrics(track)?.synced).toBe(remembered);
        }
      }),
      { numRuns: 200 }
    );
  });
});

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import { FakeAudio, playerSong as librarySong } from '#lib/testing/fake-audio.ts';

const api = vi.hoisted(() => ({
  fetchRadio: vi.fn(async (): Promise<number[]> => []),
  reportSongPlayed: vi.fn(async () => {}),
  resolveCatalogFullSong: vi.fn(async (_id: string, _signal?: AbortSignal) => ({})),
  warmCatalogSong: vi.fn(async (_id: string) => ({ started: true }))
}));
const toast = vi.hoisted(() => Object.assign(vi.fn(), { error: vi.fn() }));
const notePlayed = vi.hoisted(() => vi.fn());

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast }));
vi.mock('#lib/api-client.ts', async (importOriginal) => ({
  ApiError: (await importOriginal<typeof import('#lib/api-client.ts')>()).ApiError,
  catalogFullUrl: (id: string) => `/api/mh/api/catalog/full/${id}`,
  coverThumbUrl: () => null,
  fetchRadio: api.fetchRadio,
  reportSongPlayed: api.reportSongPlayed,
  resolveCatalogFullSong: api.resolveCatalogFullSong,
  toPlayerSong: vi.fn(),
  warmCatalogSong: api.warmCatalogSong
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed, songsById: new Map() }
}));

const MEDIA_ERR_SRC_NOT_SUPPORTED = 4;

let fetchMock: ReturnType<typeof vi.fn>;

async function loadPlayer() {
  const { playerStore, initPlayer, localPlayback } = await import('./player.svelte');
  const { catalogPlayerSong } = await import('#lib/catalog-song.ts');
  initPlayer();
  const catalogSong = (deezerId: string) =>
    catalogPlayerSong({
      deezerId,
      title: `Catalog ${deezerId}`,
      artist: 'Artist',
      album: 'Album',
      coverUrl: null
    });
  return { playerStore, localPlayback, catalogSong, audio: FakeAudio.instances.at(-1)! };
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(() => {
  vi.resetModules();
  FakeAudio.instances.length = 0;
  api.fetchRadio.mockReset().mockResolvedValue([]);
  api.reportSongPlayed.mockClear();
  api.resolveCatalogFullSong.mockReset().mockResolvedValue({});
  api.warmCatalogSong.mockReset().mockResolvedValue({ started: true });
  toast.mockClear();
  toast.error.mockClear();
  notePlayed.mockClear();
  fetchMock = vi.fn(async () => ({ ok: true }));
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', { hidden: false });
  vi.stubGlobal('navigator', { audioSession: { type: 'auto' } });
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => vi.unstubAllGlobals());

describe('a catalog track', () => {
  it('streams from the catalog once its full version is found, with no file pre-flight', async () => {
    const { playerStore, catalogSong, audio } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101')], 0);

    expect(api.resolveCatalogFullSong).toHaveBeenCalledWith('101', expect.any(AbortSignal));
    expect(fetchMock).not.toHaveBeenCalled();
    expect(audio.src).toBe('/api/mh/api/catalog/full/101');
    expect(audio.play).toHaveBeenCalled();
    expect(playerStore.currentSong).toMatchObject({ id: -101, catalogId: '101' });
  });

  it('is not counted as a play: no report, nothing noted on the library', async () => {
    const { playerStore, catalogSong, audio } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101')], 0);
    audio.playFrom(30);
    await settle();

    expect(api.reportSongPlayed).not.toHaveBeenCalled();
    expect(notePlayed).not.toHaveBeenCalled();
  });

  it('never loads the decoded stream, whatever the browser says of its format', async ({
    onTestFinished
  }) => {
    const { playerStore, catalogSong, audio } = await loadPlayer();
    // Cancel the scheduled recovery before it can claim another test's audio session.
    onTestFinished(playerStore.pause);
    audio.canPlayType.mockReturnValue('');

    await playerStore.startQueue([{ ...catalogSong('101'), format: 'opus' }], 0);
    expect(audio.src).toBe('/api/mh/api/catalog/full/101');

    audio.fail(MEDIA_ERR_SRC_NOT_SUPPORTED);
    await settle();
    expect(audio.src).not.toContain('format=wav');
  });
});

describe('the next catalog track', () => {
  it('is looked up ahead by the route that gives way, one at a time', async () => {
    const { playerStore, catalogSong } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101'), catalogSong('102'), catalogSong('103')], 0);

    expect(api.resolveCatalogFullSong.mock.calls.map(([id]) => id)).toEqual(['101']);
    expect(api.warmCatalogSong.mock.calls).toEqual([['102']]);
  });

  it('is asked for again when the server was too busy', async () => {
    vi.useFakeTimers();
    try {
      api.warmCatalogSong.mockResolvedValueOnce({ started: false });
      const { playerStore, catalogSong } = await loadPlayer();

      await playerStore.startQueue([catalogSong('101'), catalogSong('102')], 0);
      await vi.advanceTimersByTimeAsync(60_000);

      expect(api.warmCatalogSong.mock.calls).toEqual([['102'], ['102']]);
    } finally {
      vi.useRealTimers();
    }
  });

  it('is not looked up when what follows is a library song', async () => {
    const { playerStore, catalogSong } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101'), librarySong(5)], 0);

    expect(api.warmCatalogSong).not.toHaveBeenCalled();
  });
});

describe('a catalog track skipped while it is looked up', () => {
  it('does not take over from the song playing when that one is picked again', async () => {
    const { playerStore, localPlayback, catalogSong, audio } = await loadPlayer();
    await playerStore.startQueue([catalogSong('101'), catalogSong('102')], 0);
    let found!: (value: object) => void;
    api.resolveCatalogFullSong.mockImplementationOnce(
      () => new Promise((resolve) => (found = resolve))
    );
    localPlayback.next();
    await vi.waitFor(() => expect(api.resolveCatalogFullSong).toHaveBeenCalledTimes(2));

    await playerStore.startQueue([catalogSong('101'), catalogSong('103')], 0);
    found({});
    await settle();

    expect(playerStore.currentSong?.id).toBe(-101);
    expect(audio.src).toBe('/api/mh/api/catalog/full/101');
    expect(playerStore.upNextSlice(5).map((song) => song.id)).toEqual([-103]);
  });

  it('leaves the one that is next by now looked up ahead', async () => {
    const { playerStore, localPlayback, catalogSong } = await loadPlayer();
    let warmed!: (value: { started: boolean }) => void;
    api.warmCatalogSong.mockImplementationOnce(() => new Promise((resolve) => (warmed = resolve)));
    await playerStore.startQueue([catalogSong('101'), catalogSong('102'), catalogSong('103')], 0);
    localPlayback.next();
    await vi.waitFor(() => expect(playerStore.currentSong?.id).toBe(-102));

    warmed({ started: true });
    await settle();

    expect(api.warmCatalogSong.mock.calls).toEqual([['102'], ['103']]);
  });

  it('has its lookup ended by the next pick, and by stopping, without a message', async () => {
    api.resolveCatalogFullSong.mockImplementation(
      (_id, signal) =>
        new Promise((_, reject) =>
          signal!.addEventListener('abort', () => reject(new Error('aborted')))
        )
    );
    const { playerStore, catalogSong } = await loadPlayer();
    const signals = () =>
      api.resolveCatalogFullSong.mock.calls.map(([, signal]) => signal!.aborted);

    void playerStore.startQueue([catalogSong('101'), catalogSong('102')], 0);
    await vi.waitFor(() => expect(signals()).toEqual([false]));
    void playerStore.startQueue([catalogSong('102')], 0);
    await vi.waitFor(() => expect(signals()).toEqual([true, false]));
    playerStore.stop();
    await settle();

    expect(signals()).toEqual([true, true]);
    expect(toast.error).not.toHaveBeenCalled();
  });
});

describe('a catalog track no full version exists for', () => {
  const notFound = async () => {
    const { ApiError } = await import('#lib/api-client.ts');
    return new ApiError('Nothing found', 'not_found', 404);
  };

  it('says so and moves on to the next track', async () => {
    api.resolveCatalogFullSong.mockImplementation(async (id) => {
      if (id === '101') throw await notFound();
      return {};
    });
    const { playerStore, catalogSong, audio } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101'), catalogSong('102')], 0);

    expect(toast.error).toHaveBeenCalledWith('No full version found for Catalog 101', {
      description: undefined
    });
    await vi.waitFor(() => expect(playerStore.currentSong?.id).toBe(-102));
    expect(audio.src).toBe('/api/mh/api/catalog/full/102');
  });

  it('stays put when nothing follows it', async () => {
    api.resolveCatalogFullSong.mockRejectedValue(await notFound());
    const { playerStore, catalogSong, audio } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101')], 0);
    await settle();

    expect(toast.error).toHaveBeenCalledTimes(1);
    expect(audio.src).toBe('');
    expect(audio.play).not.toHaveBeenCalled();
  });

  it('gives up after three in a row rather than walking the whole album', async () => {
    api.resolveCatalogFullSong.mockRejectedValue(await notFound());
    const { playerStore, catalogSong, audio } = await loadPlayer();
    const album = ['101', '102', '103', '104', '105', '106'].map(catalogSong);

    await playerStore.startQueue(album, 0);
    await vi.waitFor(() => expect(toast.error).toHaveBeenCalledTimes(4));
    await settle();

    expect(toast.error).toHaveBeenCalledTimes(4);
    expect(audio.play).not.toHaveBeenCalled();
  });
});

describe('the station', () => {
  it('is never asked for a queue of catalog tracks alone: it ends at its last track', async () => {
    const { playerStore, catalogSong, audio } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101')], 0);
    audio.playFrom(200);
    audio.loopToStart();
    await settle();

    expect(api.fetchRadio).not.toHaveBeenCalled();
    expect(playerStore.hasNext).toBe(false);
  });

  it('is seeded from a library song of the list, and never told a catalog id', async () => {
    const { playerStore, catalogSong } = await loadPlayer();

    await playerStore.startQueue([catalogSong('101'), librarySong(5)], 0);
    await settle();

    expect(api.fetchRadio).toHaveBeenCalledTimes(1);
    const [seed, heard] = api.fetchRadio.mock.calls[0] as unknown as [number, number[]];
    expect(seed).toBe(5);
    expect(heard).toEqual([5]);
  });
});

describe("what the account's session is told", () => {
  it('names only the library songs of a mixed queue, at the place the current one has among them', async () => {
    const { playerStore, localPlayback, catalogSong } = await loadPlayer();

    await playerStore.startQueue([librarySong(1), catalogSong('101'), librarySong(2)], 2);

    expect(localPlayback.state()).toMatchObject({ queue: [1, 2], queueIndex: 1 });
  });

  it('never carries a catalog id while a catalog track is the current one', async () => {
    const { playerStore, localPlayback, catalogSong } = await loadPlayer();

    await playerStore.startQueue([librarySong(1), catalogSong('101'), librarySong(2)], 1);

    const state = localPlayback.state();
    expect(state?.song.catalogId).toBe('101');
    expect(state?.queue).toEqual([1, 2]);
  });
});

describe('a catalog track the library has by now', () => {
  it('plays from the library when its turn comes, and the one playing is left alone', async () => {
    const { playerStore, localPlayback, catalogSong, audio } = await loadPlayer();
    await playerStore.startQueue(['101', '102', '103'].map(catalogSong), 0);
    const loaded = audio.src;

    localPlayback.adoptArrived((song) =>
      song.catalogId === '103'
        ? undefined
        : ({ id: 5, title: 'Own', artist: 'Artist', fileName: 'own.flac' } as ApiSong)
    );

    expect(playerStore.currentSong?.id).toBe(-101);
    expect(audio.src).toBe(loaded);
    expect(playerStore.upNextSlice(5).map((song) => song.id)).toEqual([5, -103]);

    localPlayback.next();
    await vi.waitFor(() => expect(playerStore.currentSong?.id).toBe(5));
  });

  it('leaves the one on the element alone while Next is still being looked up', async () => {
    const { playerStore, localPlayback, catalogSong } = await loadPlayer();
    await playerStore.startQueue([catalogSong('101'), catalogSong('102'), catalogSong('103')], 0);
    api.resolveCatalogFullSong.mockImplementationOnce(() => new Promise(() => {}));
    localPlayback.next();

    localPlayback.adoptArrived((song) =>
      song.catalogId === '101'
        ? ({ id: 5, title: 'Own', artist: 'Artist', fileName: 'own.flac' } as ApiSong)
        : undefined
    );
    playerStore.pause();

    expect(playerStore.currentSong?.id).toBe(-101);
    expect(playerStore.upNextSlice(5).map((song) => song.id)).toEqual([-102, -103]);
  });

  it('plays from the library when the same song comes round again later in the queue', async () => {
    const { playerStore, localPlayback, catalogSong } = await loadPlayer();
    const song = catalogSong('101');
    await playerStore.startQueue([song, song, catalogSong('102')], 0);

    localPlayback.adoptArrived((item) =>
      item.catalogId === '101'
        ? ({ id: 5, title: 'Own', artist: 'Artist', fileName: 'own.flac' } as ApiSong)
        : undefined
    );

    expect(playerStore.currentSong?.id).toBe(-101);
    expect(playerStore.upNextSlice(5).map((item) => item.id)).toEqual([5, -102]);
  });

  it('is told apart as close to its end, when what follows is still to be loaded', async () => {
    const { playerStore, localPlayback, catalogSong, audio } = await loadPlayer();
    await playerStore.startQueue([catalogSong('101'), catalogSong('102')], 0);
    audio.duration = 200;
    audio.dispatchEvent(new Event('loadedmetadata'));

    audio.playFrom(100);
    expect(localPlayback.endsSoon()).toBe(false);
    audio.playFrom(180);
    expect(localPlayback.endsSoon()).toBe(true);
  });
});

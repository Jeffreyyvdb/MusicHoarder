import { flushSync } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type { AlbumSummaryDto, ApiSong } from '#lib/api-client.ts';

const SONG_COUNT = 10_000;

function makeLibrary(count: number): { songs: ApiSong[]; albums: AlbumSummaryDto[] } {
  const songs: ApiSong[] = [];
  const albums: AlbumSummaryDto[] = [];
  const albumSongIds = new Map<string, number[]>();

  for (let i = 1; i <= count; i++) {
    const artistIdx = i % 250;
    const albumIdx = i % 800;
    const artist =
      artistIdx % 5 === 0 ? `Artist ${artistIdx};Guest ${artistIdx}` : `Artist ${artistIdx}`;
    const album = `Album ${albumIdx}`;
    const key = `/music/Artist ${artistIdx}/${album}`;
    songs.push({
      id: i,
      fileName: `${i}.flac`,
      sourcePath: `/src/${i}.flac`,
      destinationPath: `${key}/${i}.flac`,
      fileSizeBytes: 30_000_000,
      durationSeconds: 210,
      title: `Track ${i}`,
      artist: `Artist ${artistIdx}`,
      albumArtist: `Artist ${artistIdx}`,
      artists: artist,
      album,
      year: 2000 + (albumIdx % 26),
      isBuilt: true,
      originKind: 'Scanned',
      enrichmentStatus: 'Matched',
      likedAtUtc: i % 10 === 0 ? '2026-01-01T00:00:00Z' : null
    } as ApiSong);

    let ids = albumSongIds.get(key);
    if (!ids) {
      ids = [];
      albumSongIds.set(key, ids);
    }
    ids.push(i);
  }

  for (const [key, songIds] of albumSongIds) {
    const first = songs[songIds[0] - 1];
    albums.push({
      key,
      folderKeys: [key],
      title: first.album ?? 'Album',
      artist: first.albumArtist ?? 'Artist',
      year: first.year ?? 2020,
      trackIds: songIds,
      trackCount: songIds.length,
      discCount: 1,
      byteSize: songIds.length * 30_000_000,
      durationSeconds: songIds.length * 210,
      addedAtUtc: '2026-01-01T00:00:00Z',
      coverSongId: songIds[0]
    } as unknown as AlbumSummaryDto);
  }

  return { songs, albums };
}

const dataset = makeLibrary(SONG_COUNT);

vi.mock('#lib/api/songs.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/songs.ts')>()),
  currentGrantors: () => [],
  fetchAlbums: vi.fn(async () => dataset.albums),
  fetchAlbumsIfChanged: vi.fn(async () => ({
    notModified: false as const,
    data: dataset.albums,
    etag: '"a1"'
  })),
  fetchSongsIfChanged: vi.fn(async () => ({
    notModified: false as const,
    data: dataset.songs,
    etag: '"s1"'
  })),
  likeSong: vi.fn(async (id: number) => ({ id, likedAtUtc: '2026-09-24T10:00:00Z' })),
  unlikeSong: vi.fn(async (id: number) => ({ id, likedAtUtc: null }))
}));
vi.mock('#lib/api/overview.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/overview.ts')>()),
  openProgressStream: () => () => {}
}));

describe('songsStore.toggleLike 10,000-song benchmark', () => {
  it('measures wall time and derived recomputation counts across 10 toggles', async () => {
    const { songsStore } = await import('./songs.svelte.ts');
    await songsStore.loadSongs();
    const release = songsStore.retainViews();
    flushSync();

    let songsRecomputed = 0;
    let songsByIdRecomputed = 0;
    let albumsRecomputed = 0;
    let builtSongsRecomputed = 0;
    let trackListSongsRecomputed = 0;
    let leadArtistGroupsRecomputed = 0;
    let enrichmentCountsRecomputed = 0;

    let prev = {
      songs: songsStore.songs,
      songsById: songsStore.songsById,
      albums: songsStore.albums,
      builtSongs: songsStore.builtSongs,
      trackListSongs: songsStore.trackListSongs,
      leadArtistGroups: songsStore.leadArtistGroups,
      enrichmentStatusCounts: songsStore.enrichmentStatusCounts
    };

    const ITERATIONS = 10;
    const t0 = performance.now();
    for (let i = 0; i < ITERATIONS; i++) {
      await songsStore.toggleLike(1);
      flushSync();
      // Read all deriveds (as mounted views + retainViews do)
      const cur = {
        songs: songsStore.songs,
        songsById: songsStore.songsById,
        albums: songsStore.albums,
        builtSongs: songsStore.builtSongs,
        trackListSongs: songsStore.trackListSongs,
        leadArtistGroups: songsStore.leadArtistGroups,
        enrichmentStatusCounts: songsStore.enrichmentStatusCounts
      };
      if (cur.songs !== prev.songs) songsRecomputed++;
      if (cur.songsById !== prev.songsById) songsByIdRecomputed++;
      if (cur.albums !== prev.albums) albumsRecomputed++;
      if (cur.builtSongs !== prev.builtSongs) builtSongsRecomputed++;
      if (cur.trackListSongs !== prev.trackListSongs) trackListSongsRecomputed++;
      if (cur.leadArtistGroups !== prev.leadArtistGroups) leadArtistGroupsRecomputed++;
      if (cur.enrichmentStatusCounts !== prev.enrichmentStatusCounts) enrichmentCountsRecomputed++;
      prev = cur;
    }
    const elapsedMs = performance.now() - t0;

    console.log(
      `[10k toggleLike] ${ITERATIONS} toggles: total=${elapsedMs.toFixed(2)}ms avg=${(elapsedMs / ITERATIONS).toFixed(2)}ms | recomputations: songs=${songsRecomputed} songsById=${songsByIdRecomputed} albums=${albumsRecomputed} builtSongs=${builtSongsRecomputed} trackListSongs=${trackListSongsRecomputed} leadArtistGroups=${leadArtistGroupsRecomputed} enrichmentCounts=${enrichmentCountsRecomputed}`
    );

    release();
    expect(songsStore.songs).toHaveLength(SONG_COUNT);
    expect(songsRecomputed).toBe(0);
    expect(songsByIdRecomputed).toBe(0);
    expect(albumsRecomputed).toBe(0);
    expect(builtSongsRecomputed).toBe(0);
    expect(trackListSongsRecomputed).toBe(0);
    expect(leadArtistGroupsRecomputed).toBe(0);
    expect(enrichmentCountsRecomputed).toBe(0);
  });
});

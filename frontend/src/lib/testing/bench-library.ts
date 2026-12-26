import type { AlbumSummaryDto, ApiSong, LibraryPlaylist } from '#lib/api-client.ts';

export function makeLibrary(
  count: number,
  songOverrides?: (i: number, artistIdx: number, albumIdx: number) => Partial<ApiSong>
): {
  songs: ApiSong[];
  albums: AlbumSummaryDto[];
  playlists: LibraryPlaylist[];
} {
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
      likedAtUtc: i % 10 === 0 ? '2026-01-01T00:00:00Z' : null,
      ...songOverrides?.(i, artistIdx, albumIdx)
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

  const playlists: LibraryPlaylist[] = [
    {
      id: 1,
      name: 'Heavy Rotation',
      source: null,
      songIds: [1, 2, 3, 4, 5, 6, 7, 8, 9, 10],
      addedSongIds: [],
      missingCount: 0,
      exportToLibrary: false,
      createdAtUtc: '2026-01-01T00:00:00Z',
      updatedAtUtc: '2026-01-05T00:00:00Z'
    }
  ];

  return { songs, albums, playlists };
}

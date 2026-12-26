import type {
  AlbumSummary,
  AlbumSummaryDto,
  ApiSong,
  GroupSummary,
  LibraryPlaylist
} from '#lib/api-client.ts';

export function song(overrides: Partial<ApiSong> & { id: number }): ApiSong {
  return {
    sourcePath: `/music/source/${overrides.id}.flac`,
    destinationPath: `/music/library/${overrides.id}.flac`,
    isBuilt: true,
    fileName: `${overrides.id}.flac`,
    fileSizeBytes: 10_000_000,
    artist: 'Daft Punk',
    albumArtist: 'Daft Punk',
    album: 'Discovery',
    title: `Track ${overrides.id}`,
    enrichmentStatus: 'Enriched',
    originKind: 'Downloaded',
    originSource: 'DirectUrl',
    ...overrides
  };
}

export function album(
  overrides: Partial<AlbumSummary> & { key: string; title: string; artist: string }
): AlbumSummary {
  const songs = overrides.songs ?? [];
  return {
    folderKeys: [overrides.key],
    nameKey: `${overrides.artist.toLowerCase()}::${overrides.title.toLowerCase()}`,
    year: 2001,
    trackCount: songs.length,
    durationSeconds: songs.length * 200,
    byteSize: songs.length * 10_000_000,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: songs[0]?.id ?? null,
    addedAtUtc: '2026-01-10T00:00:00Z',
    playCount: 0,
    trackIds: songs.map((s) => s.id),
    coverUrl: null,
    songs,
    ...overrides
  };
}

export function albumCard(over: Partial<AlbumSummaryDto> = {}): AlbumSummaryDto {
  const artist = over.artist ?? 'Kanye West';
  const title = over.title ?? 'MBDTF';
  return {
    key: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    folderKeys: [],
    nameKey: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    title,
    artist,
    year: null,
    trackCount: 0,
    durationSeconds: 0,
    byteSize: 0,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: null,
    addedAtUtc: null,
    playCount: 0,
    trackIds: [],
    ...over
  };
}

export function artist(
  overrides: Partial<GroupSummary> & { key: string; label: string }
): GroupSummary {
  return {
    albumCount: 1,
    trackCount: 2,
    durationSeconds: 400,
    byteSize: 20_000_000,
    coverArtist: overrides.label,
    coverTitle: 'Discovery',
    coverUrl: null,
    ...overrides
  };
}

export function playlist(
  overrides: Partial<LibraryPlaylist> & { id: number; name: string }
): LibraryPlaylist {
  return {
    source: null,
    songIds: [],
    addedSongIds: [],
    missingCount: 0,
    exportToLibrary: false,
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-05T00:00:00Z',
    ...overrides
  };
}

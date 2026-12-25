import type { ApiSong, UpdateAlbumMetadataRequest } from '#lib/api-client.ts';

export const ALBUM_TAG_FIELDS = ['album', 'albumArtist', 'artist', 'year', 'genre'] as const;

export type AlbumTagField = (typeof ALBUM_TAG_FIELDS)[number];
export type AlbumTagValues = Record<AlbumTagField, string>;
export type AlbumMixedFlags = Record<AlbumTagField, boolean>;

export type AlbumEditSnapshot = {
  songIds: number[];
  coverSongId: number | null;
  values: AlbumTagValues;
  baseline: AlbumTagValues;
  mixed: AlbumMixedFlags;
  snapshotTitle: string;
  snapshotArtist: string;
  trackCount: number;
  hasDestination: boolean;
};

export function createEmptyAlbumTagValues(): AlbumTagValues {
  return {
    album: '',
    albumArtist: '',
    artist: '',
    year: '',
    genre: ''
  };
}

export function createEmptyAlbumMixedFlags(): AlbumMixedFlags {
  return {
    album: false,
    albumArtist: false,
    artist: false,
    year: false,
    genre: false
  };
}

function summarizeStringField(
  tracks: readonly ApiSong[],
  pick: (song: ApiSong) => string | null | undefined
): { value: string; mixed: boolean } {
  if (tracks.length === 0) return { value: '', mixed: false };
  const first = (pick(tracks[0]) ?? '').trim();
  for (let i = 1; i < tracks.length; i += 1) {
    const next = (pick(tracks[i]) ?? '').trim();
    if (next !== first) {
      return { value: '', mixed: true };
    }
  }
  return { value: first, mixed: false };
}

function summarizeYearField(tracks: readonly ApiSong[]): { value: string; mixed: boolean } {
  if (tracks.length === 0) return { value: '', mixed: false };
  const first = tracks[0].year != null ? String(tracks[0].year) : '';
  for (let i = 1; i < tracks.length; i += 1) {
    const next = tracks[i].year != null ? String(tracks[i].year) : '';
    if (next !== first) {
      return { value: '', mixed: true };
    }
  }
  return { value: first, mixed: false };
}

export function seedAlbumSnapshot(
  tracks: readonly ApiSong[],
  fallbackTitle = '',
  fallbackArtist = ''
): AlbumEditSnapshot {
  const album = summarizeStringField(tracks, (s) => s.album);
  const albumArtist = summarizeStringField(tracks, (s) => s.albumArtist);
  const artist = summarizeStringField(tracks, (s) => s.artist);
  const year = summarizeYearField(tracks);
  const genre = summarizeStringField(tracks, (s) => s.genre);

  const values: AlbumTagValues = {
    album: album.value,
    albumArtist: albumArtist.value,
    artist: artist.value,
    year: year.value,
    genre: genre.value
  };

  const mixed: AlbumMixedFlags = {
    album: album.mixed,
    albumArtist: albumArtist.mixed,
    artist: artist.mixed,
    year: year.mixed,
    genre: genre.mixed
  };

  return {
    songIds: tracks.map((t) => t.id),
    coverSongId: tracks[0]?.id ?? null,
    values,
    baseline: { ...values },
    mixed,
    snapshotTitle: (album.value || fallbackTitle).trim(),
    snapshotArtist: (albumArtist.value || artist.value || fallbackArtist).trim(),
    trackCount: tracks.length,
    hasDestination: tracks.some((t) => Boolean(t.destinationPath))
  };
}

export function hasUnsavedAlbumChanges(values: AlbumTagValues, baseline: AlbumTagValues): boolean {
  return ALBUM_TAG_FIELDS.some((field) => values[field] !== baseline[field]);
}

export class AlbumNumericTagError extends Error {
  readonly field = 'year' as const;

  constructor() {
    super('Year must be a positive whole number.');
  }
}

function parseYear(raw: string): number | undefined {
  const trimmed = raw.trim();
  if (!trimmed) return undefined;
  const parsed = /^\d+$/.test(trimmed) ? Number.parseInt(trimmed, 10) : Number.NaN;
  if (!Number.isFinite(parsed) || parsed <= 0) throw new AlbumNumericTagError();
  return parsed;
}

/**
 * Builds a sparse PATCH payload containing only fields modified from baseline.
 * Untouched fields (including mixed-value fields left empty) are omitted so per-track values
 * remain intact.
 */
export function buildUpdateAlbumMetadataPayload(
  songIds: readonly number[],
  values: AlbumTagValues,
  baseline: AlbumTagValues
): UpdateAlbumMetadataRequest {
  const payload: UpdateAlbumMetadataRequest = {
    songIds: [...songIds]
  };

  if (values.album !== baseline.album) {
    payload.album = values.album.trim();
  }
  if (values.albumArtist !== baseline.albumArtist) {
    payload.albumArtist = values.albumArtist.trim();
  }
  if (values.artist !== baseline.artist) {
    payload.artist = values.artist.trim();
  }
  if (values.genre !== baseline.genre) {
    payload.genre = values.genre.trim();
  }

  if (values.year !== baseline.year) {
    const parsedYear = parseYear(values.year);
    if (parsedYear !== undefined) {
      payload.year = parsedYear;
    } else if (baseline.year !== '') {
      payload.clearYear = true;
    }
  }

  return payload;
}

export function formatAlbumSubtitle(
  snapshotTitle: string,
  snapshotArtist: string,
  trackCount: number
): string {
  const tracksLabel = `${trackCount} ${trackCount === 1 ? 'track' : 'tracks'}`;
  const parts = [snapshotTitle.trim(), snapshotArtist.trim(), tracksLabel].filter(Boolean);
  return parts.join(' · ');
}

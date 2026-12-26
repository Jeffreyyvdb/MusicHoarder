import type { ApiSong, UpdateAlbumMetadataRequest } from '#lib/api-client.ts';

export const ALBUM_STRING_FIELDS = [
  'album',
  'albumArtist',
  'artist',
  'genre',
  'label',
  'catalogNumber',
  'releaseDate',
  'albumArtistSort'
] as const;

export const ALBUM_NUMERIC_FIELDS = ['year', 'totalDiscs'] as const;

export const ALBUM_TAG_FIELDS = [
  ...ALBUM_STRING_FIELDS,
  ...ALBUM_NUMERIC_FIELDS,
  'isCompilation'
] as const;

export type AlbumStringField = (typeof ALBUM_STRING_FIELDS)[number];
export type AlbumNumericField = (typeof ALBUM_NUMERIC_FIELDS)[number];
export type AlbumTagField = (typeof ALBUM_TAG_FIELDS)[number];

export type AlbumTagValues = Record<AlbumStringField | AlbumNumericField, string> & {
  /** null means unset or mixed across tracks; true/false means uniform or explicitly chosen. */
  isCompilation: boolean | null;
};

export type AlbumMixedFlags = Record<AlbumTagField, boolean>;

export type AlbumTrackSeed = ApiSong & {
  catalogNumber?: string | null;
  albumArtistSort?: string | null;
  isCompilation?: boolean | null;
};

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
    totalDiscs: '',
    genre: '',
    label: '',
    catalogNumber: '',
    releaseDate: '',
    albumArtistSort: '',
    isCompilation: null
  };
}

export function createEmptyAlbumMixedFlags(): AlbumMixedFlags {
  return {
    album: false,
    albumArtist: false,
    artist: false,
    year: false,
    totalDiscs: false,
    genre: false,
    label: false,
    catalogNumber: false,
    releaseDate: false,
    albumArtistSort: false,
    isCompilation: false
  };
}

function summarizeStringField(
  tracks: readonly AlbumTrackSeed[],
  pick: (song: AlbumTrackSeed) => string | null | undefined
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

function summarizeBooleanField(
  tracks: readonly AlbumTrackSeed[],
  pick: (song: AlbumTrackSeed) => boolean | null | undefined
): { value: boolean | null; mixed: boolean } {
  if (tracks.length === 0) return { value: null, mixed: false };
  const first = pick(tracks[0]);
  const allUnset = tracks.every((t) => pick(t) == null);
  if (allUnset) return { value: null, mixed: false };
  const normalizedFirst = Boolean(first);
  for (let i = 1; i < tracks.length; i += 1) {
    if (Boolean(pick(tracks[i])) !== normalizedFirst) {
      return { value: null, mixed: true };
    }
  }
  return { value: normalizedFirst, mixed: false };
}

export function seedAlbumSnapshot(
  tracks: readonly AlbumTrackSeed[],
  fallbackTitle = '',
  fallbackArtist = ''
): AlbumEditSnapshot {
  const album = summarizeStringField(tracks, (s) => s.album);
  const albumArtist = summarizeStringField(tracks, (s) => s.albumArtist);
  const artist = summarizeStringField(tracks, (s) => s.artist);
  const year = summarizeStringField(tracks, (s) => s.year?.toString());
  const totalDiscs = summarizeStringField(tracks, (s) => s.totalDiscs?.toString());
  const genre = summarizeStringField(tracks, (s) => s.genre);
  const label = summarizeStringField(tracks, (s) => s.label);
  const catalogNumber = summarizeStringField(tracks, (s) => s.catalogNumber);
  const releaseDate = summarizeStringField(tracks, (s) => s.releaseDate);
  const albumArtistSort = summarizeStringField(tracks, (s) => s.albumArtistSort);
  const isCompilation = summarizeBooleanField(tracks, (s) => s.isCompilation);

  const values: AlbumTagValues = {
    album: album.value,
    albumArtist: albumArtist.value,
    artist: artist.value,
    year: year.value,
    totalDiscs: totalDiscs.value,
    genre: genre.value,
    label: label.value,
    catalogNumber: catalogNumber.value,
    releaseDate: releaseDate.value,
    albumArtistSort: albumArtistSort.value,
    isCompilation: isCompilation.value
  };

  const mixed: AlbumMixedFlags = {
    album: album.mixed,
    albumArtist: albumArtist.mixed,
    artist: artist.mixed,
    year: year.mixed,
    totalDiscs: totalDiscs.mixed,
    genre: genre.mixed,
    label: label.mixed,
    catalogNumber: catalogNumber.mixed,
    releaseDate: releaseDate.mixed,
    albumArtistSort: albumArtistSort.mixed,
    isCompilation: isCompilation.mixed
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

const ALBUM_NUMERIC_LABELS: Record<AlbumNumericField, string> = {
  year: 'Year',
  totalDiscs: 'Total discs'
};

export class AlbumNumericTagError extends Error {
  readonly field: AlbumNumericField;

  constructor(field: AlbumNumericField = 'year') {
    super(`${ALBUM_NUMERIC_LABELS[field]} must be a positive whole number.`);
    this.field = field;
  }
}

function parsePositiveInt(raw: string, field: AlbumNumericField): number | undefined {
  const trimmed = raw.trim();
  if (!trimmed) return undefined;
  const parsed = /^\d+$/.test(trimmed) ? Number.parseInt(trimmed, 10) : Number.NaN;
  if (!Number.isFinite(parsed) || parsed <= 0) throw new AlbumNumericTagError(field);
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

  for (const field of ALBUM_STRING_FIELDS) {
    if (values[field] !== baseline[field]) {
      payload[field] = values[field].trim();
    }
  }

  if (values.year !== baseline.year) {
    const parsedYear = parsePositiveInt(values.year, 'year');
    if (parsedYear !== undefined) {
      payload.year = parsedYear;
    } else if (baseline.year !== '') {
      payload.clearYear = true;
    }
  }

  if (values.totalDiscs !== baseline.totalDiscs) {
    const parsedTotalDiscs = parsePositiveInt(values.totalDiscs, 'totalDiscs');
    if (parsedTotalDiscs !== undefined) {
      payload.totalDiscs = parsedTotalDiscs;
    } else if (baseline.totalDiscs !== '') {
      payload.clearTotalDiscs = true;
    }
  }

  if (values.isCompilation !== baseline.isCompilation && values.isCompilation != null) {
    payload.isCompilation = values.isCompilation;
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

import type { ApiSong, EnrichmentDetail, UpdateSongMetadataRequest } from '#lib/api-client.ts';

export const TAG_FIELDS = [
  'title',
  'artist',
  'albumArtist',
  'album',
  'year',
  'trackNumber',
  'discNumber',
  'genre'
] as const;

export type TagField = (typeof TAG_FIELDS)[number];
export type TagValues = Record<TagField, string>;

export type NumericTagField = 'year' | 'trackNumber' | 'discNumber';

export type NumericTagFlags = {
  year: boolean;
  trackNumber: boolean;
  discNumber: boolean;
};

export class NumericFieldValidationError extends Error {
  readonly field: NumericTagField;

  constructor(field: NumericTagField, message: string) {
    super(message);
    this.name = 'NumericFieldValidationError';
    this.field = field;
  }
}

export type TrackEditInitial = {
  title?: string | null;
  artist?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  genre?: string | null;
  destinationPath?: string | null;
  fileName?: string;
};

export type TrackEditSnapshot = {
  songId: number;
  values: TagValues;
  baseline: TagValues;
  hadNumericValue: NumericTagFlags;
  snapshotTitle: string;
  snapshotArtist: string;
  snapshotFileName: string;
  hasDestination: boolean;
};

export function createEmptyTagValues(): TagValues {
  return {
    title: '',
    artist: '',
    albumArtist: '',
    album: '',
    year: '',
    trackNumber: '',
    discNumber: '',
    genre: ''
  };
}

function resolveNumericSeed(
  storeVal: number | null | undefined,
  initialVal: number | null | undefined
): string {
  const chosen = storeVal !== undefined ? storeVal : initialVal;
  return chosen != null ? String(chosen) : '';
}

export function seedTrackSnapshot(
  songId: number,
  storeSong: ApiSong | null,
  initial?: TrackEditInitial
): TrackEditSnapshot {
  const values: TagValues = {
    title: (storeSong?.title ?? initial?.title ?? '').trim(),
    artist: (storeSong?.artist ?? initial?.artist ?? '').trim(),
    albumArtist: (storeSong?.albumArtist ?? initial?.albumArtist ?? '').trim(),
    album: (storeSong?.album ?? initial?.album ?? '').trim(),
    year: resolveNumericSeed(storeSong?.year, initial?.year),
    trackNumber: resolveNumericSeed(storeSong?.trackNumber, initial?.trackNumber),
    discNumber: resolveNumericSeed(storeSong?.discNumber, initial?.discNumber),
    genre: (storeSong?.genre ?? initial?.genre ?? '').trim()
  };

  return {
    songId,
    values,
    baseline: { ...values },
    hadNumericValue: {
      year: values.year !== '',
      trackNumber: values.trackNumber !== '',
      discNumber: values.discNumber !== ''
    },
    snapshotTitle: values.title,
    snapshotArtist: values.artist,
    snapshotFileName: (storeSong?.fileName ?? initial?.fileName ?? '').trim(),
    hasDestination: Boolean(storeSong?.destinationPath ?? initial?.destinationPath)
  };
}

export function mergeHydratedDetail(
  currentValues: TagValues,
  currentBaseline: TagValues,
  dirtyFields: ReadonlySet<TagField>,
  hadNumericValue: NumericTagFlags,
  detail: Pick<EnrichmentDetail, 'current' | 'destinationPath'>,
  currentSnapshotTitle: string,
  currentSnapshotArtist: string
): {
  values: TagValues;
  baseline: TagValues;
  hadNumericValue: NumericTagFlags;
  snapshotTitle: string;
  snapshotArtist: string;
} {
  const nextValues: TagValues = { ...currentValues };
  const nextBaseline: TagValues = { ...currentBaseline };
  const nextHadNumericValue: NumericTagFlags = { ...hadNumericValue };
  let snapshotTitle = currentSnapshotTitle;
  let snapshotArtist = currentSnapshotArtist;

  const cur = detail.current;
  if (cur != null) {
    const stringFields: readonly ('title' | 'artist' | 'albumArtist' | 'album' | 'genre')[] = [
      'title',
      'artist',
      'albumArtist',
      'album',
      'genre'
    ];
    for (const field of stringFields) {
      const incoming = cur[field];
      if (incoming != null && !dirtyFields.has(field)) {
        const trimmed = incoming.trim();
        nextValues[field] = trimmed;
        nextBaseline[field] = trimmed;
      }
    }

    const numericFields: readonly ('year' | 'trackNumber' | 'discNumber')[] = [
      'year',
      'trackNumber',
      'discNumber'
    ];
    for (const field of numericFields) {
      const incoming = cur[field];
      if (incoming != null) {
        nextHadNumericValue[field] = true;
        if (!dirtyFields.has(field)) {
          const str = String(incoming);
          nextValues[field] = str;
          nextBaseline[field] = str;
        }
      }
    }

    if (!snapshotTitle && cur.title != null) {
      snapshotTitle = cur.title.trim();
    }
    if (!snapshotArtist && cur.artist != null) {
      snapshotArtist = cur.artist.trim();
    }
  }

  return {
    values: nextValues,
    baseline: nextBaseline,
    hadNumericValue: nextHadNumericValue,
    snapshotTitle,
    snapshotArtist
  };
}

export function hasUnsavedTagChanges(values: TagValues, baseline: TagValues): boolean {
  return TAG_FIELDS.some((field) => values[field] !== baseline[field]);
}

export function parseOptionalPositiveInt(
  raw: string,
  label: string,
  field?: NumericTagField
): number | undefined {
  const trimmed = raw.trim();
  if (!trimmed) return undefined;
  const makeError = () => {
    const message = `${label} must be a positive whole number.`;
    return field ? new NumericFieldValidationError(field, message) : new Error(message);
  };
  if (!/^\d+$/.test(trimmed)) {
    throw makeError();
  }
  const parsed = Number.parseInt(trimmed, 10);
  if (!Number.isFinite(parsed) || parsed <= 0) {
    throw makeError();
  }
  return parsed;
}

export function buildUpdateMetadataPayload(
  values: TagValues,
  hadNumericValue: NumericTagFlags
): UpdateSongMetadataRequest {
  const parsedYear = parseOptionalPositiveInt(values.year, 'Year', 'year');
  const parsedTrackNumber = parseOptionalPositiveInt(values.trackNumber, 'Track #', 'trackNumber');
  const parsedDiscNumber = parseOptionalPositiveInt(values.discNumber, 'Disc #', 'discNumber');

  const payload: UpdateSongMetadataRequest = {
    title: values.title.trim(),
    artist: values.artist.trim(),
    albumArtist: values.albumArtist.trim(),
    album: values.album.trim(),
    genre: values.genre.trim()
  };

  if (parsedYear !== undefined) {
    payload.year = parsedYear;
  } else if (hadNumericValue.year) {
    payload.clearYear = true;
  }

  if (parsedTrackNumber !== undefined) {
    payload.trackNumber = parsedTrackNumber;
  } else if (hadNumericValue.trackNumber) {
    payload.clearTrackNumber = true;
  }

  if (parsedDiscNumber !== undefined) {
    payload.discNumber = parsedDiscNumber;
  } else if (hadNumericValue.discNumber) {
    payload.clearDiscNumber = true;
  }

  return payload;
}

export function formatTrackSubtitle(
  snapshotTitle: string,
  snapshotArtist: string,
  snapshotFileName: string
): string {
  const primary = snapshotTitle.trim() || snapshotFileName.trim();
  const secondary = snapshotArtist.trim();
  if (primary && secondary) return `${primary} · ${secondary}`;
  return primary || secondary;
}

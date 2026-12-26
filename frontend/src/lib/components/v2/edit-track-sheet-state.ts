import type {
  ApiSong,
  EnrichmentDetail,
  TrackLyricsResponse,
  UpdateSongLyricsRequest,
  UpdateSongMetadataRequest
} from '#lib/api-client.ts';

export const STRING_TAG_FIELDS = [
  'title',
  'artist',
  'albumArtist',
  'album',
  'genre',
  'composer',
  'label',
  'catalogNumber',
  'releaseDate',
  'artistSort',
  'albumArtistSort'
] as const;

export const NUMERIC_TAG_FIELDS = ['year', 'trackNumber', 'discNumber', 'totalDiscs'] as const;

export const TAG_FIELDS = [...STRING_TAG_FIELDS, ...NUMERIC_TAG_FIELDS, 'isCompilation'] as const;

export type StringTagField = (typeof STRING_TAG_FIELDS)[number];
export type NumericTagField = (typeof NUMERIC_TAG_FIELDS)[number];
export type TagField = (typeof TAG_FIELDS)[number];

export type TagValues = Record<StringTagField | NumericTagField, string> & {
  isCompilation: boolean;
};

export type NumericTagFlags = Record<NumericTagField, boolean>;

export type TrackEditInitial = {
  title?: string | null;
  artist?: string | null;
  albumArtist?: string | null;
  album?: string | null;
  year?: number | null;
  trackNumber?: number | null;
  discNumber?: number | null;
  totalDiscs?: number | null;
  genre?: string | null;
  composer?: string | null;
  label?: string | null;
  catalogNumber?: string | null;
  releaseDate?: string | null;
  artistSort?: string | null;
  albumArtistSort?: string | null;
  isCompilation?: boolean | null;
  destinationPath?: string | null;
  fileName?: string;
};

export type LyricsMode = 'synced' | 'plain';

export type LyricsEditValues = {
  syncedLyrics: string;
  plainLyrics: string;
  isInstrumental: boolean;
};

export type LyricsField = keyof LyricsEditValues;

export function createEmptyLyricsValues(): LyricsEditValues {
  return {
    syncedLyrics: '',
    plainLyrics: '',
    isInstrumental: false
  };
}

export function seedLyricsValues(lyrics?: TrackLyricsResponse | null): LyricsEditValues {
  if (!lyrics) return createEmptyLyricsValues();
  const isInstrumental = Boolean(lyrics.isInstrumental || lyrics.lyricsStatus === 'Instrumental');
  return {
    syncedLyrics: lyrics.synced ?? '',
    plainLyrics: lyrics.plain ?? '',
    isInstrumental
  };
}

export function mergeHydratedLyrics(
  currentValues: LyricsEditValues,
  currentBaseline: LyricsEditValues,
  dirtyFields: ReadonlySet<LyricsField>,
  incoming: TrackLyricsResponse
): {
  values: LyricsEditValues;
  baseline: LyricsEditValues;
} {
  const seeded = seedLyricsValues(incoming);
  const nextValues: LyricsEditValues = { ...currentValues };
  const nextBaseline: LyricsEditValues = { ...currentBaseline };

  if (!dirtyFields.has('syncedLyrics')) {
    nextValues.syncedLyrics = seeded.syncedLyrics;
    nextBaseline.syncedLyrics = seeded.syncedLyrics;
  }
  if (!dirtyFields.has('plainLyrics')) {
    nextValues.plainLyrics = seeded.plainLyrics;
    nextBaseline.plainLyrics = seeded.plainLyrics;
  }
  if (!dirtyFields.has('isInstrumental')) {
    nextValues.isInstrumental = seeded.isInstrumental;
    nextBaseline.isInstrumental = seeded.isInstrumental;
  }

  return { values: nextValues, baseline: nextBaseline };
}

export function defaultLyricsMode(values: LyricsEditValues): LyricsMode {
  if (values.syncedLyrics.trim()) return 'synced';
  if (values.plainLyrics.trim()) return 'plain';
  return 'synced';
}

export function hasUnsavedLyricsChanges(
  values: LyricsEditValues,
  baseline: LyricsEditValues
): boolean {
  return (
    values.syncedLyrics !== baseline.syncedLyrics ||
    values.plainLyrics !== baseline.plainLyrics ||
    values.isInstrumental !== baseline.isInstrumental
  );
}

export function buildUpdateLyricsPayload(values: LyricsEditValues): UpdateSongLyricsRequest {
  if (values.isInstrumental) {
    return {
      isInstrumental: true,
      syncedLyrics: null,
      plainLyrics: null
    };
  }
  return {
    isInstrumental: false,
    syncedLyrics: values.syncedLyrics.trim() ? values.syncedLyrics : null,
    plainLyrics: values.plainLyrics.trim() ? values.plainLyrics : null
  };
}

export function buildTrackEditInitial(
  song: ApiSong,
  detail?: Pick<
    EnrichmentDetail,
    | 'current'
    | 'composer'
    | 'label'
    | 'catalogNumber'
    | 'releaseDate'
    | 'artistSort'
    | 'albumArtistSort'
    | 'isCompilation'
    | 'totalDiscs'
  > | null
): TrackEditInitial {
  return {
    title: song.title,
    artist: song.artist,
    albumArtist: song.albumArtist,
    album: song.album,
    year: song.year,
    trackNumber: song.trackNumber,
    discNumber: detail?.current?.discNumber,
    totalDiscs: detail?.totalDiscs ?? song.totalDiscs,
    genre: detail?.current?.genre ?? song.genre,
    composer: detail?.composer,
    label: detail?.label ?? song.label,
    catalogNumber: detail?.catalogNumber,
    releaseDate: detail?.releaseDate ?? song.releaseDate,
    artistSort: detail?.artistSort,
    albumArtistSort: detail?.albumArtistSort,
    isCompilation: detail?.isCompilation,
    destinationPath: song.destinationPath,
    fileName: song.fileName
  };
}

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
    totalDiscs: '',
    genre: '',
    composer: '',
    label: '',
    catalogNumber: '',
    releaseDate: '',
    artistSort: '',
    albumArtistSort: '',
    isCompilation: false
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
    totalDiscs: resolveNumericSeed(storeSong?.totalDiscs, initial?.totalDiscs),
    genre: (storeSong?.genre ?? initial?.genre ?? '').trim(),
    composer: (initial?.composer ?? '').trim(),
    label: (storeSong?.label ?? initial?.label ?? '').trim(),
    catalogNumber: (initial?.catalogNumber ?? '').trim(),
    releaseDate: (storeSong?.releaseDate ?? initial?.releaseDate ?? '').trim(),
    artistSort: (initial?.artistSort ?? '').trim(),
    albumArtistSort: (initial?.albumArtistSort ?? '').trim(),
    isCompilation: Boolean(initial?.isCompilation)
  };

  return {
    songId,
    values,
    baseline: { ...values },
    hadNumericValue: {
      year: values.year !== '',
      trackNumber: values.trackNumber !== '',
      discNumber: values.discNumber !== '',
      totalDiscs: values.totalDiscs !== ''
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
  detail: Pick<
    EnrichmentDetail,
    | 'current'
    | 'destinationPath'
    | 'composer'
    | 'label'
    | 'catalogNumber'
    | 'releaseDate'
    | 'artistSort'
    | 'albumArtistSort'
    | 'isCompilation'
    | 'totalDiscs'
  >,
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
    const coreStringFields: readonly ('title' | 'artist' | 'albumArtist' | 'album' | 'genre')[] = [
      'title',
      'artist',
      'albumArtist',
      'album',
      'genre'
    ];
    for (const field of coreStringFields) {
      const incoming = cur[field];
      if (incoming != null && !dirtyFields.has(field)) {
        const trimmed = incoming.trim();
        nextValues[field] = trimmed;
        nextBaseline[field] = trimmed;
      }
    }

    const coreNumericFields: readonly ('year' | 'trackNumber' | 'discNumber')[] = [
      'year',
      'trackNumber',
      'discNumber'
    ];
    for (const field of coreNumericFields) {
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

  const extendedStringFields: readonly (
    | 'composer'
    | 'label'
    | 'catalogNumber'
    | 'releaseDate'
    | 'artistSort'
    | 'albumArtistSort'
  )[] = ['composer', 'label', 'catalogNumber', 'releaseDate', 'artistSort', 'albumArtistSort'];
  for (const field of extendedStringFields) {
    const incoming = detail[field];
    if (incoming != null && !dirtyFields.has(field)) {
      const trimmed = incoming.trim();
      nextValues[field] = trimmed;
      nextBaseline[field] = trimmed;
    }
  }

  if (detail.totalDiscs != null) {
    nextHadNumericValue.totalDiscs = true;
    if (!dirtyFields.has('totalDiscs')) {
      const str = String(detail.totalDiscs);
      nextValues.totalDiscs = str;
      nextBaseline.totalDiscs = str;
    }
  }

  if (detail.isCompilation != null && !dirtyFields.has('isCompilation')) {
    nextValues.isCompilation = detail.isCompilation;
    nextBaseline.isCompilation = detail.isCompilation;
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

export function hasAnyUnsavedTrackChanges(
  tagValues: TagValues,
  tagBaseline: TagValues,
  lyricsValues: LyricsEditValues,
  lyricsBaseline: LyricsEditValues
): boolean {
  return (
    hasUnsavedTagChanges(tagValues, tagBaseline) ||
    hasUnsavedLyricsChanges(lyricsValues, lyricsBaseline)
  );
}

const NUMERIC_TAG_LABELS: Record<NumericTagField, string> = {
  year: 'Year',
  trackNumber: 'Track #',
  discNumber: 'Disc #',
  totalDiscs: 'Total discs'
};

/** A numeric tag that does not parse, with the field to mark and focus. */
export class NumericTagError extends Error {
  readonly field: NumericTagField;

  constructor(field: NumericTagField) {
    super(`${NUMERIC_TAG_LABELS[field]} must be a positive whole number.`);
    this.field = field;
  }
}

function parseNumericTag(values: TagValues, field: NumericTagField): number | undefined {
  const trimmed = values[field].trim();
  if (!trimmed) return undefined;
  const parsed = /^\d+$/.test(trimmed) ? Number.parseInt(trimmed, 10) : Number.NaN;
  if (!Number.isFinite(parsed) || parsed <= 0) throw new NumericTagError(field);
  return parsed;
}

export function buildUpdateMetadataPayload(
  values: TagValues,
  hadNumericValue: NumericTagFlags,
  baseline: TagValues
): UpdateSongMetadataRequest {
  const parsedYear = parseNumericTag(values, 'year');
  const parsedTrackNumber = parseNumericTag(values, 'trackNumber');
  const parsedDiscNumber = parseNumericTag(values, 'discNumber');
  const parsedTotalDiscs = parseNumericTag(values, 'totalDiscs');

  // Only what was changed: a field the sheet has not loaded yet is blank here, not on the song.
  const payload: UpdateSongMetadataRequest = {};
  for (const field of STRING_TAG_FIELDS) {
    if (values[field] !== baseline[field]) payload[field] = values[field].trim();
  }

  if (values.isCompilation !== baseline.isCompilation) {
    payload.isCompilation = values.isCompilation;
  }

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

  if (parsedTotalDiscs !== undefined) {
    payload.totalDiscs = parsedTotalDiscs;
  } else if (hadNumericValue.totalDiscs) {
    payload.clearTotalDiscs = true;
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

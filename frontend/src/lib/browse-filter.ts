/**
 * Orthogonal "Organize by" filter applied to the library on top of section filters.
 *
 * Artist/year index grids link into the library at `/library?artist=<name>` /
 * `/library?year=<n>` (`?year=unknown` for the no-year bucket). `LibraryV2` parses
 * the URL with `parseBrowseFilter` and narrows `fetchSongsIfChanged()` with `applyBrowseFilter`
 * before its usual album grouping.
 */
import type { ReadonlyURLSearchParams } from '$app/state';
import {
  decadeKeyForYear,
  discreteArtistsForSong,
  genresForSong,
  isLosslessSong,
  isLossySong,
  UNKNOWN_GROUP,
  type ApiSong,
  type AudioFormatFilter
} from '#lib/api/songs.ts';

const UNKNOWN_ARTIST = 'Unknown Artist';
const UNKNOWN_PARAM = UNKNOWN_GROUP.toLowerCase(); // "unknown"

export interface BrowseFilter {
  /**
   * Match on `(albumArtist ?? artist ?? "Unknown Artist")` or any discrete credited artist,
   * case-insensitive — so a multi-artist track is reachable from each artist the Artists grid
   * lists it under, while old combined-label links keep working.
   */
  artist?: string;
  /** Match on `song.year`. Use the sentinel below for the no-year bucket. */
  year?: number;
  /** True when the year param was the "unknown" bucket (songs with no year). */
  yearUnknown?: boolean;
  /** Match any ';'-separated genre token on `song.genre`, case-insensitive. */
  genre?: string;
  /** Decade start year (e.g. `1990` for `"1990s"`). */
  decade?: number;
  /** True when the decade param was `"unknown"` (songs with no year). */
  decadeUnknown?: boolean;
  /** Audio format filter (`"lossless"` or `"lossy"`). */
  format?: AudioFormatFilter;
}

function songArtist(song: ApiSong): string {
  return (song.albumArtist ?? song.artist ?? UNKNOWN_ARTIST).trim() || UNKNOWN_ARTIST;
}

export function parseAudioFormatParam(raw: string | null): AudioFormatFilter | null {
  if (!raw) return null;
  const normalized = raw.trim().toLowerCase();
  if (normalized === 'lossless' || normalized === 'lossy') return normalized;
  return null;
}

export function parseBrowseFilter(params: ReadonlyURLSearchParams): BrowseFilter | null {
  const filter: BrowseFilter = {};
  let hasAny = false;

  const artist = params.get('artist');
  if (artist != null && artist.trim().length > 0) {
    filter.artist = artist.trim();
    hasAny = true;
  }

  const year = params.get('year');
  if (year != null && year.trim().length > 0) {
    if (year.trim().toLowerCase() === UNKNOWN_PARAM) {
      filter.yearUnknown = true;
      hasAny = true;
    } else {
      const parsed = Number.parseInt(year, 10);
      if (Number.isFinite(parsed)) {
        filter.year = parsed;
        hasAny = true;
      }
    }
  }

  const genre = params.get('genre');
  if (genre != null && genre.trim().length > 0) {
    filter.genre = genre.trim();
    hasAny = true;
  }

  const decade = params.get('decade');
  if (decade != null && decade.trim().length > 0) {
    const trimmed = decade.trim().toLowerCase();
    if (trimmed === UNKNOWN_PARAM) {
      filter.decadeUnknown = true;
      hasAny = true;
    } else {
      const numeric = trimmed.endsWith('s') ? trimmed.slice(0, -1) : trimmed;
      const parsed = Number.parseInt(numeric, 10);
      if (Number.isFinite(parsed) && parsed > 0) {
        filter.decade = Math.floor(parsed / 10) * 10;
        hasAny = true;
      }
    }
  }

  const format = parseAudioFormatParam(params.get('format'));
  if (format != null) {
    filter.format = format;
    hasAny = true;
  }

  return hasAny ? filter : null;
}

export function applyBrowseFilter(songs: ApiSong[], filter: BrowseFilter | null): ApiSong[] {
  if (!filter) return songs;
  const artistTarget = filter.artist?.toLowerCase() ?? null;
  const genreTarget = filter.genre?.toLowerCase() ?? null;
  const decadeKey = filter.decadeUnknown
    ? UNKNOWN_PARAM
    : filter.decade != null
      ? `${filter.decade}s`
      : null;

  return songs.filter((s) => {
    if (artistTarget != null) {
      const matchesArtist =
        songArtist(s).toLowerCase() === artistTarget ||
        discreteArtistsForSong(s).some((name) => name.toLowerCase() === artistTarget);
      if (!matchesArtist) return false;
    }
    if (filter.yearUnknown) {
      if (typeof s.year === 'number' && Number.isFinite(s.year) && s.year > 0) return false;
    } else if (filter.year != null) {
      if (s.year !== filter.year) return false;
    }
    if (genreTarget != null) {
      if (!genresForSong(s).some((g) => g.toLowerCase() === genreTarget)) return false;
    }
    if (decadeKey != null) {
      if (decadeKeyForYear(s.year) !== decadeKey) return false;
    }
    if (filter.format === 'lossless' && !isLosslessSong(s)) return false;
    if (filter.format === 'lossy' && !isLossySong(s)) return false;
    return true;
  });
}

export type BrowseFilterKey = 'artist' | 'genre' | 'decade' | 'year' | 'format';

export interface BrowseFilterChip {
  key: BrowseFilterKey;
  label: string;
  ariaLabel: string;
}

export function formatLabel(format: AudioFormatFilter): string {
  return format === 'lossless' ? 'Lossless' : 'Lossy';
}

export function browseFilterChips(filter: BrowseFilter): BrowseFilterChip[] {
  const chips: BrowseFilterChip[] = [];
  if (filter.artist != null) {
    chips.push({
      key: 'artist',
      label: filter.artist,
      ariaLabel: `Remove artist filter ${filter.artist}`
    });
  }
  if (filter.genre != null) {
    chips.push({
      key: 'genre',
      label: filter.genre,
      ariaLabel: `Remove genre filter ${filter.genre}`
    });
  }
  if (filter.decadeUnknown) {
    chips.push({
      key: 'decade',
      label: UNKNOWN_GROUP,
      ariaLabel: `Remove decade filter ${UNKNOWN_GROUP}`
    });
  } else if (filter.decade != null) {
    const label = `${filter.decade}s`;
    chips.push({
      key: 'decade',
      label,
      ariaLabel: `Remove decade filter ${label}`
    });
  }
  if (filter.yearUnknown) {
    chips.push({
      key: 'year',
      label: UNKNOWN_GROUP,
      ariaLabel: `Remove year filter ${UNKNOWN_GROUP}`
    });
  } else if (filter.year != null) {
    const label = String(filter.year);
    chips.push({
      key: 'year',
      label,
      ariaLabel: `Remove year filter ${label}`
    });
  }
  if (filter.format != null) {
    const label = formatLabel(filter.format);
    chips.push({
      key: 'format',
      label,
      ariaLabel: `Remove format filter ${label}`
    });
  }
  return chips;
}

export function browseFilterLabel(filter: BrowseFilter): string {
  return browseFilterChips(filter)
    .map((chip) => chip.label)
    .join(' · ');
}

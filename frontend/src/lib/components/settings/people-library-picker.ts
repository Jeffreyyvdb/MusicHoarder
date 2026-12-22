import type { AlbumSummaryDto, FriendGrantView } from '#lib/api-client.ts';
import { rankRowsBySearch, type SearchEntry } from '#lib/search/match.ts';

/** Cap rendered dropdown rows per query so filtering stays responsive on large libraries. */
export const MAX_PICKER_RESULTS = 25;

export interface PickerArtist {
  /** Normalized artist key (`trim().toLowerCase()`), matching `FriendsEndpoints.CreateGrant`. */
  key: string;
  /** Canonical display name from the owner's library. */
  name: string;
  albumCount: number;
  trackCount: number;
}

export type PickerSelection =
  | {
      scope: 'album';
      key: string;
      artist: string;
      album: string;
      year: number | null;
      trackCount: number;
      coverSongId: number | null;
    }
  | {
      scope: 'artist';
      key: string;
      artist: string;
      albumCount: number;
    };

/**
 * Normalize an artist or album name the same way `FriendsEndpoints.CreateGrant` does
 * (`Trim().ToLower()`), so duplicate/coverage checks match the backend's grant key.
 */
export function normalizeGrantKey(value: string | null | undefined): string {
  return (value ?? '').trim().toLowerCase();
}

/** Deterministic album ordering for browsing before a query is typed. */
export function sortPickerAlbums(albums: readonly AlbumSummaryDto[]): AlbumSummaryDto[] {
  return [...albums].sort(
    (a, b) =>
      a.title.localeCompare(b.title, undefined, { sensitivity: 'base' }) ||
      a.artist.localeCompare(b.artist, undefined, { sensitivity: 'base' }) ||
      (a.year ?? 0) - (b.year ?? 0) ||
      a.key.localeCompare(b.key)
  );
}

/**
 * Derive a deduplicated, alphabetically sorted artist list with album counts from library albums.
 */
export function derivePickerArtists(albums: readonly AlbumSummaryDto[]): PickerArtist[] {
  const byKey = new Map<string, PickerArtist>();
  for (const album of albums) {
    const name = album.artist.trim();
    if (!name) continue;
    const key = normalizeGrantKey(name);
    const existing = byKey.get(key);
    if (existing) {
      existing.albumCount += 1;
      existing.trackCount += album.trackCount;
    } else {
      byKey.set(key, {
        key,
        name,
        albumCount: 1,
        trackCount: album.trackCount
      });
    }
  }
  return [...byKey.values()].sort((a, b) =>
    a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })
  );
}

/** True when the album is already shared directly or covered by an artist or library grant. */
export function isAlbumCoveredByGrants(
  album: Pick<AlbumSummaryDto, 'artist' | 'title'>,
  grants: readonly FriendGrantView[]
): boolean {
  const artistKey = normalizeGrantKey(album.artist);
  const albumKey = normalizeGrantKey(album.title);
  for (const grant of grants) {
    if (grant.scope === 'Library') return true;
    if (grant.scope === 'Artist' && normalizeGrantKey(grant.artist) === artistKey) return true;
    if (
      grant.scope === 'Album' &&
      normalizeGrantKey(grant.artist) === artistKey &&
      normalizeGrantKey(grant.album) === albumKey
    ) {
      return true;
    }
  }
  return false;
}

/** True when the artist is already shared directly or covered by a library grant. */
export function isArtistCoveredByGrants(
  artistName: string,
  grants: readonly FriendGrantView[]
): boolean {
  const artistKey = normalizeGrantKey(artistName);
  for (const grant of grants) {
    if (grant.scope === 'Library') return true;
    if (grant.scope === 'Artist' && normalizeGrantKey(grant.artist) === artistKey) return true;
  }
  return false;
}

const albumSearchCache = new WeakMap<AlbumSummaryDto, SearchEntry<AlbumSummaryDto>>();
const artistSearchCache = new WeakMap<PickerArtist, SearchEntry<PickerArtist>>();

const pickerAlbumFields = (album: AlbumSummaryDto) => [album.title, album.artist];
const pickerArtistFields = (artist: PickerArtist) => [artist.name];

/** Return up to `limit` matching albums ranked by relevance, or the first `limit` when empty. */
export function filterPickerAlbums(
  albums: readonly AlbumSummaryDto[],
  query: string,
  limit: number = MAX_PICKER_RESULTS,
  cache: WeakMap<AlbumSummaryDto, SearchEntry<AlbumSummaryDto>> = albumSearchCache
): AlbumSummaryDto[] {
  return rankRowsBySearch(albums, query, pickerAlbumFields, limit, cache);
}

/** Return up to `limit` matching artists ranked by relevance, or the first `limit` when empty. */
export function filterPickerArtists(
  artists: readonly PickerArtist[],
  query: string,
  limit: number = MAX_PICKER_RESULTS,
  cache: WeakMap<PickerArtist, SearchEntry<PickerArtist>> = artistSearchCache
): PickerArtist[] {
  return rankRowsBySearch(artists, query, pickerArtistFields, limit, cache);
}

/** Secondary metadata line for an album picker row (`Radiohead · 2007 · 10 tracks`). */
export function formatAlbumMeta(
  album: Pick<AlbumSummaryDto, 'artist' | 'year' | 'trackCount'>
): string {
  const parts: string[] = [];
  if (album.artist.trim()) parts.push(album.artist.trim());
  if (album.year != null) parts.push(String(album.year));
  if (album.trackCount > 0) {
    parts.push(album.trackCount === 1 ? '1 track' : `${album.trackCount} tracks`);
  }
  return parts.join(' · ');
}

/** Secondary metadata line for an artist picker row (`4 albums`). */
export function formatArtistMeta(artist: Pick<PickerArtist, 'albumCount'>): string {
  return artist.albumCount === 1 ? '1 album' : `${artist.albumCount} albums`;
}

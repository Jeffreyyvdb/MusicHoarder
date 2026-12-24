import { requestJson } from '#lib/api/core.ts';
import type { QualityVerdict } from '#lib/api-client.ts';

export type AlbumLinkStatus = 'linked' | 'localOnly' | 'pending';

/** Per-album link status for the library grid badges. */
export interface AlbumStatusInfo {
  status: AlbumLinkStatus;
  providers: string[];
  /** Latest album-reconciliation AI verdict, when graded (drives the "Wrong" red dot). */
  verdict?: QualityVerdict | null;
}

/**
 * Batch link-status for a list of albums. Returns a map keyed by `${artist}::${album}` lowercased
 * (matches {@link AlbumSummary.key}) so callers can look up each card's badge.
 */
export async function fetchAlbumCanonicalStatuses(
  albums: { artist: string; album: string }[]
): Promise<Map<string, AlbumStatusInfo>> {
  const map = new Map<string, AlbumStatusInfo>();
  if (albums.length === 0) return map;
  const results = await requestJson<
    {
      artist: string;
      album: string;
      status: AlbumLinkStatus;
      providers: string[];
      verdict?: QualityVerdict | null;
    }[]
  >('/api/albums/canonical-status', { method: 'POST', body: JSON.stringify({ albums }) });
  for (const r of results ?? []) {
    map.set(`${r.artist.toLowerCase()}::${r.album.toLowerCase()}`, {
      status: r.status,
      providers: r.providers ?? [],
      verdict: r.verdict ?? null
    });
  }
  return map;
}

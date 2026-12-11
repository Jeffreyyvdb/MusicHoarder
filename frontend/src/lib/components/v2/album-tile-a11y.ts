import type { AlbumStatusInfo, AlbumSummary } from '#lib/api-client.ts';

/**
 * Corner mark for an album whose link status needs attention, or null for none. Only the
 * exceptions are marked — a disputed match, an album on no provider — so the normal state
 * (linked, or still being checked) carries no dot: a dot on every cover said nothing. Kept as a
 * `kind` rather than a colour class so the template can tell the two apart by shape too, not
 * just hue — a `title` alone never reaches a touch tap, and colour alone doesn't survive
 * Increase Contrast or colour-blindness. The album page's status row still shows the full
 * link state, "Linked · Spotify, MusicBrainz" included.
 */
export type Badge = { kind: 'wrong' | 'localOnly'; label: string };

export function badgeFor(
  album: Pick<AlbumSummary, 'artist' | 'title'>,
  statuses?: ReadonlyMap<string, AlbumStatusInfo>
): Badge | null {
  // Canonical link-status is keyed by album name (artist+title), not the folder-based album.key —
  // cards split across releases share the same name-based status badge.
  const info = statuses?.get(`${album.artist.toLowerCase()}::${album.title.toLowerCase()}`);
  if (!info) return null;
  // A confirmed mis-match dominates the badge regardless of link state.
  if (info.verdict === 'Wrong') {
    return { kind: 'wrong', label: 'Likely wrong album — AI flagged the match' };
  }
  if (info.status === 'localOnly') {
    return { kind: 'localOnly', label: 'Local only — not on any provider' };
  }
  return null;
}

/**
 * Composes the complete accessible name for an album tile link.
 *
 * Starts with the visible text (`title`, `artist`) so speech-control users can target the link by
 * its visible label (WCAG 2.2 SC 2.5.3 Label in Name), then appends optional year, multi-edition
 * count, and status badge text so `aria-label` preserves every non-text and metadata cue (SC 1.1.1,
 * SC 2.4.4, SC 4.1.2) for both filled tiles and unbuilt off-screen placeholders.
 */
export function albumTileAccessibleName(
  album: Pick<AlbumSummary, 'title' | 'artist' | 'year' | 'folderKeys'>,
  badge: Badge | null = null
): string {
  const parts: string[] = [];
  const title = album.title.trim();
  const artist = album.artist.trim();
  if (title) parts.push(title);
  if (artist) parts.push(artist);
  if (album.year) parts.push(String(album.year));
  if (album.folderKeys.length > 1) {
    parts.push(`${album.folderKeys.length} editions`);
  }
  const badgeLabel = badge?.label.trim();
  if (badgeLabel) parts.push(badgeLabel);
  return parts.join(', ');
}

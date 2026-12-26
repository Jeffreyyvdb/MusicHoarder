import type { LibraryPlaylist, PlaylistSourceType } from '#lib/api-client.ts';

// Wording for playlists, shared by the Playlists page, a playlist's page and the Add to Playlist
// sheet so all three describe a playlist the same way.

/** Where a synced playlist comes from, as a short label ("Spotify", "YouTube"). */
export function sourceLabel(type: PlaylistSourceType): string {
  switch (type) {
    case 'spotifyLiked':
    case 'spotifyPlaylist':
      return 'Spotify';
    case 'deezer':
      return 'Deezer';
    case 'youtube':
      return 'YouTube';
    case 'imported':
      return 'Imported';
  }
}

/** True for a playlist that follows one on another service. An imported list follows nothing. */
export function isSynced(playlist: Pick<LibraryPlaylist, 'source'>): boolean {
  return playlist.source != null && playlist.source.type !== 'imported';
}

/** True for a dynamic rule-based smart playlist. */
export function isSmart(playlist: Pick<LibraryPlaylist, 'isSmart'>): boolean {
  return playlist.isSmart === true;
}

/** True when the signed-in user owns this playlist (defaulting to true when role is omitted). */
export function isPlaylistOwner(playlist: Pick<LibraryPlaylist, 'role'>): boolean {
  // oxlint-disable-next-line local/no-role-branch -- playlist collaborator role, not account UserRole
  return playlist.role == null || playlist.role === 'owner';
}

/** True when the signed-in user can add, remove, or reorder tracks on this playlist. */
export function canEditTracks(playlist: Pick<LibraryPlaylist, 'isSmart' | 'role'>): boolean {
  // oxlint-disable-next-line local/no-role-branch -- playlist collaborator role, not account UserRole
  return !isSmart(playlist) && playlist.role !== 'viewer';
}

/** True for native and imported playlists that support per-playlist collaborators. */
export function canCollaborate(playlist: Pick<LibraryPlaylist, 'source' | 'isSmart'>): boolean {
  return !isSmart(playlist) && !isSynced(playlist);
}

/** True when the playlist has at least one collaborator or is shared with the current user. */
export function isCollaborative(
  playlist: Pick<LibraryPlaylist, 'role' | 'collaborators'>
): boolean {
  return (
    (playlist.collaborators?.length ?? 0) > 0 ||
    // oxlint-disable-next-line local/no-role-branch -- playlist collaborator role, not account UserRole
    (playlist.role != null && playlist.role !== 'owner')
  );
}

/** "1 track", "42 tracks" — the app's one word for them, as the Tracks tab and album pages say. */
export function trackCountLabel(count: number): string {
  return `${count.toLocaleString()} ${count === 1 ? 'track' : 'tracks'}`;
}

/**
 * The line under a playlist's name in a list: where it comes from (for a synced or smart one) and
 * how many tracks it plays — "Spotify · 42 tracks", "Smart · 12 tracks", "YouTube · Empty".
 */
export function playlistSubtitle(
  playlist: Pick<LibraryPlaylist, 'source' | 'songIds' | 'isSmart'>
): string {
  const count = playlist.songIds.length === 0 ? 'Empty' : trackCountLabel(playlist.songIds.length);
  if (isSmart(playlist)) return `Smart · ${count}`;
  return playlist.source ? `${sourceLabel(playlist.source.type)} · ${count}` : count;
}

/** What a synced playlist is still waiting for: "8 not in your library yet", or null. */
export function missingLabel(
  playlist: Pick<LibraryPlaylist, 'source' | 'missingCount'>
): string | null {
  if (!playlist.source || playlist.missingCount <= 0) return null;
  return `${playlist.missingCount.toLocaleString()} not in your library yet`;
}

/** The kind of playlist, for its page's subtitle ("Playlist", "Collaborative Playlist · Owned by Alex", …). */
export function playlistKindLabel(
  playlist: Pick<
    LibraryPlaylist,
    'source' | 'isSmart' | 'role' | 'collaborators' | 'ownerDisplayName'
  >
): string {
  if (isSmart(playlist)) return 'Smart playlist';
  if (isCollaborative(playlist)) {
    return playlist.ownerDisplayName
      ? `Collaborative Playlist · Owned by ${playlist.ownerDisplayName}`
      : 'Collaborative Playlist';
  }
  if (!playlist.source) return 'Playlist';
  if (playlist.source.type === 'spotifyLiked') return 'Spotify Liked Songs';
  return `${sourceLabel(playlist.source.type)} playlist`;
}

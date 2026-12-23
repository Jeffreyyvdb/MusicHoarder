import { requestJson } from '#lib/api/core.ts';

export type PlaylistSourceType = 'spotifyLiked' | 'spotifyPlaylist' | 'deezer' | 'youtube';

// The collected remote playlist a playlist follows. Its tracks play first, in the remote order.
export interface PlaylistSource {
  id: number;
  type: PlaylistSourceType;
  name: string;
  imageUrl?: string | null;
  url?: string | null;
  autoSync: boolean;
  lastSyncedAtUtc?: string | null;
}

// A playlist carries song ids, joined against the /songs list like an album's trackIds.
export interface LibraryPlaylist {
  id: number;
  name: string;
  source: PlaylistSource | null;
  // What plays, in order: the synced tracks, then the ones added in MusicHoarder.
  songIds: number[];
  // The songs added in MusicHoarder — the only ones that can be removed or reordered here.
  addedSongIds: number[];
  // Synced tracks not in the library yet.
  missingCount: number;
  exportToLibrary: boolean;
  exportedAtUtc?: string | null;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface PlaylistsResponse {
  playlists: LibraryPlaylist[];
  // Whether this account's playlists can be written into the library (the library owner's only).
  canExport: boolean;
}

export interface PlaylistSongsResult {
  added: number;
  alreadyPresent: number;
  playlist: LibraryPlaylist;
}

export type PlaylistImportMatchReason = 'path' | 'filename' | 'metadata';

export interface PlaylistImportMatchedTrack {
  songId: number;
  title: string;
  artist: string;
  album?: string | null;
  durationSeconds?: number | null;
  matchReason: PlaylistImportMatchReason;
  sourceIndex: number;
}

export interface PlaylistImportUnmatchedEntry {
  sourceIndex: number;
  displayText: string;
  rawLocation: string;
}

export interface PlaylistImportPreview {
  suggestedName: string;
  fileName: string;
  totalEntries: number;
  duplicateCount: number;
  matched: PlaylistImportMatchedTrack[];
  unmatched: PlaylistImportUnmatchedEntry[];
}

export async function fetchPlaylists(): Promise<PlaylistsResponse> {
  return requestJson<PlaylistsResponse>('/api/playlists');
}

export async function createPlaylist(
  name: string,
  songIds: number[] = []
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>('/api/playlists', {
    method: 'POST',
    body: JSON.stringify({ name, songIds })
  });
}

export async function importPlaylist(name: string, songIds: number[]): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>('/api/playlists/import', {
    method: 'POST',
    body: JSON.stringify({ name, songIds })
  });
}

export async function updatePlaylist(
  id: number,
  patch: { name?: string; exportToLibrary?: boolean }
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}`, {
    method: 'PATCH',
    body: JSON.stringify(patch)
  });
}

export async function deletePlaylist(id: number): Promise<{ message: string }> {
  return requestJson(`/api/playlists/${id}`, { method: 'DELETE' });
}

export async function addPlaylistSongs(
  id: number,
  songIds: number[]
): Promise<PlaylistSongsResult> {
  return requestJson<PlaylistSongsResult>(`/api/playlists/${id}/songs`, {
    method: 'POST',
    body: JSON.stringify({ songIds })
  });
}

export async function reorderPlaylistSongs(
  id: number,
  songIds: number[]
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/songs`, {
    method: 'PUT',
    body: JSON.stringify({ songIds })
  });
}

export async function removePlaylistSong(id: number, songId: number): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/songs/${songId}`, { method: 'DELETE' });
}

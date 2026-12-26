import { requestJson } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

export type PlaylistSourceType =
  | 'spotifyLiked'
  | 'spotifyPlaylist'
  | 'deezer'
  | 'youtube'
  | 'imported';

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

export type SmartRuleMatch = 'all' | 'any';

export type SmartRuleField =
  | 'genre'
  | 'artist'
  | 'album'
  | 'title'
  | 'year'
  | 'durationSeconds'
  | 'acquiredAtUtc'
  | 'indexedAtUtc'
  | 'likedAtUtc'
  | 'rating'
  | 'playCount'
  | 'lastPlayedAtUtc';

export type SmartRuleOperator =
  | 'equals'
  | 'notEquals'
  | 'contains'
  | 'notContains'
  | 'startsWith'
  | 'endsWith'
  | 'eq'
  | 'neq'
  | 'gt'
  | 'gte'
  | 'lt'
  | 'lte'
  | 'before'
  | 'after'
  | 'inLastDays'
  | 'notInLastDays'
  | 'isEmpty'
  | 'isNotEmpty';

export type SmartRuleSortDirection = 'asc' | 'desc';

export interface SmartRuleNode {
  type: 'condition' | 'group';
  field?: SmartRuleField;
  operator?: SmartRuleOperator;
  value?: string | number | null;
  match?: SmartRuleMatch;
  rules?: SmartRuleNode[];
}

export interface SmartRuleGroup {
  match: SmartRuleMatch;
  rules: SmartRuleNode[];
}

export interface SmartPlaylistRules {
  root: SmartRuleGroup;
  sortBy?: SmartRuleField | null;
  sortDirection?: SmartRuleSortDirection | null;
  limit?: number | null;
}

export interface SmartPlaylistPreviewTrack {
  songId: number;
  title: string;
  artist: string;
  album?: string | null;
  genre?: string | null;
  year?: number | null;
  durationSeconds?: number | null;
}

export interface SmartPlaylistPreviewResponse {
  matchCount: number;
  totalMatchCount: number;
  includedCount: number;
  sampleTracks: SmartPlaylistPreviewTrack[];
}

export type PlaylistRole = 'owner' | 'editor' | 'viewer';
export type PlaylistCollaboratorRole = 'editor' | 'viewer';

export interface PlaylistCollaborator {
  userId: string;
  displayName: string;
  role: PlaylistCollaboratorRole;
  addedAtUtc: string;
}

export interface PlaylistTrackContributor {
  userId: string;
  displayName: string;
}

export interface PlaylistCollaboratorAccount {
  userId: string;
  displayName: string;
}

export interface PlaylistCollaboratorsResponse {
  owner: PlaylistCollaboratorAccount;
  collaborators: PlaylistCollaborator[];
  eligibleUsers: PlaylistCollaboratorAccount[];
}

// A playlist carries song ids, joined against the /songs list like an album's trackIds.
export interface LibraryPlaylist {
  id: number;
  name: string;
  description?: string | null;
  coverUrl?: string | null;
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
  isSmart?: boolean;
  smartRules?: SmartPlaylistRules | null;
  role?: PlaylistRole;
  ownerDisplayName?: string | null;
  collaborators?: PlaylistCollaborator[] | null;
  trackContributors?: Record<number, PlaylistTrackContributor> | null;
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

export interface PlaylistRemoveSongsResult {
  removed: number;
  skipped: number;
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
}

/** `matched` and `unmatched` hold the first rows only; the counts cover the whole file. */
export interface PlaylistImportPreview {
  /** The name to offer when the whole file is one playlist. */
  suggestedName: string | null;
  fileName: string;
  totalEntries: number;
  duplicateCount: number;
  skippedCount: number;
  /** The named playlists of a file that holds more than a plain list of songs. */
  playlists: { name: string; trackCount: number; matchedCount: number }[];
  matched: PlaylistImportMatchedTrack[];
  matchedCount: number;
  unmatched: PlaylistImportUnmatchedEntry[];
  unmatchedCount: number;
  canRequest: boolean;
  requestCount: number;
  alreadyRequestedCount: number;
  leftOutCount: number;
}

export interface PlaylistImportOptions {
  name: string;
  /** Ask for the songs the library does not have. */
  request: boolean;
  /** `sourceIndex` of each row to leave out. */
  excluded: number[];
}

export interface PlaylistImportResult {
  playlistIds: number[];
  /** How many of `playlistIds` this import made; the others it added to. */
  createdPlaylists: number;
  inLibrary: number;
  requested: number;
  alreadyRequested: number;
  leftOut: number;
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
    body: JSON.stringify({
      name,
      songIds
    })
  });
}

export async function createSmartPlaylist(
  name: string,
  rules: SmartPlaylistRules
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>('/api/playlists/smart', {
    method: 'POST',
    body: JSON.stringify({ name, rules })
  });
}

export async function updateSmartPlaylistRules(
  id: number,
  rules: SmartPlaylistRules,
  name?: string
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/rules`, {
    method: 'PUT',
    body: JSON.stringify({ name, rules })
  });
}

export async function previewSmartPlaylist(
  rules: SmartPlaylistRules,
  signal?: AbortSignal
): Promise<SmartPlaylistPreviewResponse> {
  return requestJson<SmartPlaylistPreviewResponse>('/api/playlists/smart/preview', {
    method: 'POST',
    body: JSON.stringify({ rules }),
    signal
  });
}

/** The file is sent again: the server reads it itself and trusts nothing the preview said. */
export async function importPlaylist(
  file: File,
  { name, request, excluded }: PlaylistImportOptions
): Promise<PlaylistImportResult> {
  const form = new FormData();
  form.append('file', file, file.name);
  form.append('name', name);
  form.append('request', String(request));
  form.append('excluded', excluded.join(','));
  return requestJson<PlaylistImportResult>('/api/playlists/import', { method: 'POST', body: form });
}

export async function updatePlaylist(
  id: number,
  patch: { name?: string; description?: string | null; exportToLibrary?: boolean }
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}`, {
    method: 'PATCH',
    body: JSON.stringify(patch)
  });
}

export async function uploadPlaylistCover(id: number, file: File): Promise<LibraryPlaylist> {
  const form = new FormData();
  form.append('file', file, file.name);
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/cover`, {
    method: 'PUT',
    body: form
  });
}

export async function deletePlaylistCover(id: number): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/cover`, {
    method: 'DELETE'
  });
}

/**
 * Resolves a playlist cover URL for browser `<img>` elements: relative `/api/...` paths are
 * routed through the same-origin proxy (`API_PREFIX`), while external URLs pass through unchanged.
 */
export function resolvePlaylistCoverUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  if (url.startsWith('/api/') && !url.startsWith(`${API_PREFIX}/`)) {
    return `${API_PREFIX}${url}`;
  }
  return url;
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

export async function removePlaylistSongs(
  id: number,
  songIds: number[]
): Promise<PlaylistRemoveSongsResult> {
  return requestJson<PlaylistRemoveSongsResult>(`/api/playlists/${id}/songs/remove`, {
    method: 'POST',
    body: JSON.stringify({ songIds })
  });
}

export async function fetchPlaylistCollaborators(
  id: number
): Promise<PlaylistCollaboratorsResponse> {
  return requestJson<PlaylistCollaboratorsResponse>(`/api/playlists/${id}/collaborators`);
}

export async function addPlaylistCollaborator(
  id: number,
  payload: { userId?: string; query?: string; role: PlaylistCollaboratorRole }
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/collaborators`, {
    method: 'POST',
    body: JSON.stringify(payload)
  });
}

export async function updatePlaylistCollaboratorRole(
  id: number,
  userId: string,
  role: PlaylistCollaboratorRole
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/collaborators/${userId}`, {
    method: 'PATCH',
    body: JSON.stringify({ role })
  });
}

export async function removePlaylistCollaborator(
  id: number,
  userId: string
): Promise<LibraryPlaylist> {
  return requestJson<LibraryPlaylist>(`/api/playlists/${id}/collaborators/${userId}`, {
    method: 'DELETE'
  });
}

export async function leavePlaylist(id: number): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/playlists/${id}/collaborators/me`, {
    method: 'DELETE'
  });
}

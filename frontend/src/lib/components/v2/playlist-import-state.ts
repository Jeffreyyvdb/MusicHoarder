import type { PlaylistImportMatchedTrack, PlaylistImportMatchReason } from '#lib/api-client.ts';

export const MAX_M3U_FILE_BYTES = 5 * 1024 * 1024;

export function validatePlaylistImportFile(file: Pick<File, 'name' | 'size'>): string | null {
  const lower = file.name.trim().toLowerCase();
  if (!lower.endsWith('.m3u') && !lower.endsWith('.m3u8')) {
    return 'Only .m3u and .m3u8 playlist files are supported.';
  }
  if (file.size === 0) {
    return 'The selected playlist file is empty.';
  }
  if (file.size > MAX_M3U_FILE_BYTES) {
    return 'Playlist file is too large (maximum 5 MB).';
  }
  return null;
}

export function formatMatchReason(reason: PlaylistImportMatchReason): string {
  switch (reason) {
    case 'path':
      return 'Path match';
    case 'filename':
      return 'Filename match';
    case 'metadata':
      return 'Tag match';
  }
}

export function initialSelectedSongIds(
  matched: readonly PlaylistImportMatchedTrack[]
): Set<number> {
  return new Set(matched.map((track) => track.songId));
}

export function toggleImportSelection(selected: ReadonlySet<number>, songId: number): Set<number> {
  const next = new Set(selected);
  if (next.has(songId)) next.delete(songId);
  else next.add(songId);
  return next;
}

export function orderedSelectedSongIds(
  matched: readonly PlaylistImportMatchedTrack[],
  selected: ReadonlySet<number>
): number[] {
  const ids: number[] = [];
  for (const track of matched) {
    if (selected.has(track.songId)) ids.push(track.songId);
  }
  return ids;
}

export function formatImportActionLabel(selectedCount: number): string {
  if (selectedCount <= 0) return 'Import';
  return `Import ${selectedCount} ${selectedCount === 1 ? 'Track' : 'Tracks'}`;
}

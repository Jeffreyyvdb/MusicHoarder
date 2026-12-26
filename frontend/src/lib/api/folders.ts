import { requestJson } from '#lib/api/core.ts';
import { formatOf } from '#lib/audio-formats.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import { getSongCoverUrl, getSongStreamUrl } from '#lib/media-urls.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

export interface LibraryFolderNode {
  name: string;
  path: string;
  trackCount: number;
  directTrackCount: number;
  subfolderCount: number;
  totalDurationSeconds: number;
  latestAddedAtUtc: string | null;
  children: LibraryFolderNode[];
}

export interface LibraryFolderTrack {
  id: number;
  title: string;
  artist: string;
  album: string | null;
  trackNumber: number | null;
  discNumber: number | null;
  durationSeconds: number | null;
  extension: string | null;
  hasCoverArt: boolean;
  coverVersion: string | null;
  coverUrl: string | null;
  replayGainTrackGain: number | null;
  replayGainTrackPeak: number | null;
  replayGainAlbumGain: number | null;
  replayGainAlbumPeak: number | null;
  addedAtUtc: string;
}

export interface LibraryFolderTracksResponse {
  path: string;
  recursive: boolean;
  count: number;
  totalDurationSeconds: number;
  tracks: LibraryFolderTrack[];
}

export function fetchLibraryFolders(signal?: AbortSignal): Promise<LibraryFolderNode> {
  return requestJson<LibraryFolderNode>('/api/library/folders', { signal });
}

export function fetchLibraryFolderTracks(
  path: string,
  recursive = false,
  signal?: AbortSignal
): Promise<LibraryFolderTracksResponse> {
  const params = new URLSearchParams();
  if (path) params.set('path', path);
  if (recursive) params.set('recursive', 'true');
  const qs = params.toString();
  return requestJson<LibraryFolderTracksResponse>(
    qs ? `/api/library/folders/tracks?${qs}` : '/api/library/folders/tracks',
    { signal }
  );
}

export function coverUrlForFolderTrack(track: LibraryFolderTrack): string | null {
  if (!track.hasCoverArt) return null;
  if (track.coverUrl) {
    if (track.coverUrl.startsWith(API_PREFIX) || /^https?:\/\//i.test(track.coverUrl)) {
      return track.coverUrl;
    }
    return `${API_PREFIX}${track.coverUrl.startsWith('/') ? '' : '/'}${track.coverUrl}`;
  }
  return getSongCoverUrl(track.id, undefined, track.coverVersion);
}

export function folderTrackToPlayerSong(track: LibraryFolderTrack): PlayerSong {
  const out: PlayerSong = {
    id: track.id,
    title: track.title.trim() || 'Untitled',
    artist: track.artist.trim() || 'Unknown Artist',
    streamUrl: getSongStreamUrl(track.id),
    coverUrl: coverUrlForFolderTrack(track),
    album: track.album ?? null,
    format: formatOf(track.extension)
  };
  if (track.replayGainTrackGain != null) out.replayGainTrackGain = track.replayGainTrackGain;
  if (track.replayGainTrackPeak != null) out.replayGainTrackPeak = track.replayGainTrackPeak;
  if (track.replayGainAlbumGain != null) out.replayGainAlbumGain = track.replayGainAlbumGain;
  if (track.replayGainAlbumPeak != null) out.replayGainAlbumPeak = track.replayGainAlbumPeak;
  return out;
}

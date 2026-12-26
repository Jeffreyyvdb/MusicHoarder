// Dependency-free media URL helpers and minimal song-to-player mappers.
// Kept separate from api-client.ts so public routes (like /share/[token]) and shared media
// components (Cover, VideoBackdrop, playerStore) never pull the 6,700-line authenticated API
// client into their initial JavaScript closure. All helpers here are also re-exported from
// api-client.ts so existing callers keep working without changes.

import { offlineStore } from '#lib/stores/offline.svelte.ts';
import { formatOf } from '#lib/audio-formats.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import type { ApiSong } from '#lib/api/songs.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

const UNKNOWN_ARTIST = 'Unknown Artist';

export function getSongStreamUrl(songId: number): string {
  return `${API_PREFIX}/songs/${songId}/stream`;
}

export interface SongDownloadOptions {
  format?: 'aac' | 'opus' | 'mp3';
  bitrate?: 128 | 192 | 256 | 320;
}

export function getSongDownloadUrl(songId: number, options?: SongDownloadOptions): string {
  const base = `${API_PREFIX}/songs/${songId}/download`;
  const params = new URLSearchParams();
  if (options?.format) params.set('format', options.format);
  if (options?.bitrate) params.set('bitrate', String(options.bitrate));
  const qs = params.size > 0 ? `?${params.toString()}` : '';
  return `${base}${qs}`;
}

export function getAlbumDownloadUrl(albumKey: string): string {
  return `${API_PREFIX}/api/albums/download?key=${encodeURIComponent(albumKey)}`;
}

export function getPlaylistDownloadUrl(playlistId: number): string {
  return `${API_PREFIX}/api/playlists/${playlistId}/download`;
}

export function getPlaylistExportUrl(playlistId: number, format: 'm3u8' | 'csv'): string {
  return `${API_PREFIX}/api/playlists/${playlistId}/export?format=${encodeURIComponent(format)}`;
}

export function getSongVideoStreamUrl(songId: number): string {
  return `${API_PREFIX}/songs/${songId}/video/stream`;
}

export function catalogFullUrl(deezerId: string): string {
  return `${API_PREFIX}/api/catalog/full/${encodeURIComponent(deezerId)}`;
}

/**
 * Proxy URL for a track's album artwork. The endpoint 404s when the track has no art. Pass `size`
 * (CSS px) to get a small cached WebP thumbnail instead of the full-resolution original — the backend
 * clamps to its nearest size bucket. Omit `size` for the original (downloads / full-screen).
 */
export function getSongCoverUrl(songId: number, size?: number, version?: string | null): string {
  const local = offlineStore.cover(songId);
  if (local) return local;
  const base = `${API_PREFIX}/songs/${songId}/cover`;
  // The cover's content version: when present, the API answers with an immutable Cache-Control,
  // so a changed cover (new version) is a new URL and never a stale cached one.
  if (size) {
    const sizeStr = String(Math.round(size));
    return version
      ? `${base}?size=${sizeStr}&v=${encodeURIComponent(version)}`
      : `${base}?size=${sizeStr}`;
  }
  return version ? `${base}?v=${encodeURIComponent(version)}` : base;
}

/** Marks our cover-endpoint URLs so {@link coverThumbUrl} only appends a size to those. */
export function isOwnCoverUrl(url: string): boolean {
  return url.startsWith(`${API_PREFIX}/songs/`) && url.includes('/cover');
}

/**
 * Appends a `?size=` thumbnail request to a cover URL **only** when it points at our own cover
 * endpoint; external URLs (e.g. a Spotify CDN image) are returned unchanged.
 */
export function coverThumbUrl(url: string | null | undefined, size: number): string | null {
  if (!url) return null;
  if (!isOwnCoverUrl(url)) return url;
  const sep = url.includes('?') ? '&' : '?';
  return `${url}${sep}size=${Math.round(size)}`;
}

/** Cover version token per song id, from the last songs list — used when a row borrows another track's cover URL. */
let coverVersionById: ReadonlyMap<number, string> = new Map();

/** Store the latest song cover versions from `fetchSongsIfChanged()`. */
export function setCoverVersions(versions: ReadonlyMap<number, string>): void {
  coverVersionById = versions;
}

/** Forget stored cover versions on sign-out. */
export function resetCoverVersions(): void {
  coverVersionById = new Map();
}

/** Look up a remembered cover version by song id. */
export function getCoverVersion(songId: number): string | undefined {
  return coverVersionById.get(songId);
}

/** The row's own cover version, falling back to the id-keyed map (shared rows carry the field; older lists may not). */
export function coverVersionOf(
  song: Pick<ApiSong, 'id' | 'coverVersion'>
): string | null | undefined {
  return song.coverVersion ?? coverVersionById.get(song.id);
}

/**
 * Cover URL for a song: an explicit {@link ApiSong.albumArt} (Spotify pages), else the lazy
 * cover endpoint when the backend flagged {@link ApiSong.hasCoverArt}, else null (initials tile).
 */
export function coverUrlForSong(song: ApiSong): string | null {
  if (song.albumArt) return song.albumArt;
  return song.hasCoverArt ? getSongCoverUrl(song.id, undefined, coverVersionOf(song)) : null;
}

/**
 * Map an {@link ApiSong} to the minimal {@link PlayerSong} the audio store
 * needs, applying the same title/artist fallbacks used across the play call
 * sites. `fallbackArtist` is typically the owning album's artist.
 */
export function toPlayerSong(song: ApiSong, fallbackArtist: string): PlayerSong {
  const out: PlayerSong = {
    id: song.id,
    title: (song.title ?? song.fileName).trim() || song.fileName,
    artist: (song.artist ?? fallbackArtist).trim() || fallbackArtist,
    streamUrl: getSongStreamUrl(song.id),
    coverUrl: coverUrlForSong(song),
    album: song.album ?? null,
    format: formatOf(song.extension)
  };
  if (song.replayGainTrackGain != null) out.replayGainTrackGain = song.replayGainTrackGain;
  if (song.replayGainTrackPeak != null) out.replayGainTrackPeak = song.replayGainTrackPeak;
  if (song.replayGainAlbumGain != null) out.replayGainAlbumGain = song.replayGainAlbumGain;
  if (song.replayGainAlbumPeak != null) out.replayGainAlbumPeak = song.replayGainAlbumPeak;
  return out;
}

/** Album-artist fallback for a library song row (matches `artistOf` in `track-list-view.svelte.ts`). */
export function artistOfSong(song: Pick<ApiSong, 'albumArtist' | 'artist'>): string {
  return (song.albumArtist ?? song.artist ?? '').trim() || UNKNOWN_ARTIST;
}

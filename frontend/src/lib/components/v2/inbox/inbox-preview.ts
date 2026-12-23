import {
  getSongStreamUrl,
  toPlayerSong,
  type DuplicateMember,
  type QualitySongRow,
  type ReviewQueueSong
} from '#lib/api-client.ts';
import { formatOf } from '#lib/audio-formats.ts';
import { inboxPreviewStore, type InboxPreviewStatus } from '#lib/stores/inbox-preview.svelte.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';
import { coverUrlForSongId } from './song-cover';

const UNKNOWN_ARTIST = 'Unknown Artist';

/** Extracts a file extension (with leading dot) from a file name or path, or null when absent. */
export function extensionFromFileName(fileName: string | null | undefined): string | null {
  const trimmed = (fileName ?? '').trim();
  if (!trimmed) return null;
  const baseName = trimmed.split(/[/\\]/).pop() ?? '';
  const dot = baseName.lastIndexOf('.');
  if (dot <= 0 || dot === baseName.length - 1) return null;
  return baseName.slice(dot);
}

/** Maps a Tag review queue row to a playable {@link PlayerSong}. */
export function reviewSongToPlayerSong(song: ReviewQueueSong): PlayerSong {
  const fallbackArtist = (song.albumArtist ?? song.originalArtist ?? '').trim() || UNKNOWN_ARTIST;
  const base = toPlayerSong(song, fallbackArtist);
  const title =
    (song.title ?? '').trim() || (song.originalTitle ?? '').trim() || base.title || song.fileName;
  const album = (song.album ?? song.originalAlbum ?? '').trim() || null;
  const format = base.format ?? formatOf(extensionFromFileName(song.fileName));
  return {
    ...base,
    title,
    album,
    format
  };
}

/** Maps a Duplicate tracks copy member to a playable {@link PlayerSong}. */
export function duplicateMemberToPlayerSong(member: DuplicateMember): PlayerSong {
  const title = (member.title ?? '').trim() || member.fileName;
  const artist = (member.artist ?? member.albumArtist ?? '').trim() || UNKNOWN_ARTIST;
  return {
    id: member.id,
    title,
    artist,
    streamUrl: getSongStreamUrl(member.id),
    coverUrl: coverUrlForSongId(member.id),
    album: (member.album ?? '').trim() || null,
    format: formatOf(member.extension) ?? formatOf(extensionFromFileName(member.fileName))
  };
}

/** Maps an AI flagged quality row to a playable {@link PlayerSong}. */
export function qualityRowToPlayerSong(row: QualitySongRow): PlayerSong {
  const title = (row.title ?? '').trim() || row.fileName;
  const artist = (row.artist ?? '').trim() || UNKNOWN_ARTIST;
  return {
    id: row.songId,
    title,
    artist,
    streamUrl: getSongStreamUrl(row.songId),
    coverUrl: coverUrlForSongId(row.songId),
    album: (row.album ?? '').trim() || null,
    format: formatOf(extensionFromFileName(row.fileName))
  };
}

/** True when `song` is the currently loaded track in the player and actively playing. */
export function isPreviewPlaying(
  song: PlayerSong,
  currentSong: PlayerSong | null,
  isPlaying: boolean
): boolean {
  return (
    isPlaying &&
    currentSong !== null &&
    currentSong.id === song.id &&
    currentSong.streamUrl === song.streamUrl
  );
}

/** Status of `song` in the Inbox preview player (`idle` when another track is loaded). */
export function previewStatusForSong(
  song: PlayerSong,
  currentSong: PlayerSong | null,
  status: InboxPreviewStatus
): InboxPreviewStatus {
  if (
    currentSong === null ||
    currentSong.id !== song.id ||
    currentSong.streamUrl !== song.streamUrl
  ) {
    return 'idle';
  }
  return status;
}

/** Plays, pauses, cancels, or retries `song` through the isolated {@link inboxPreviewStore}. */
export function toggleInboxPreview(song: PlayerSong): Promise<void> {
  return inboxPreviewStore.toggle(song);
}

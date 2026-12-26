import type { ApiSong, UpdateSongMetadataResponse } from '#lib/api-client.ts';

export const MAX_COVER_BYTES = 10 * 1024 * 1024;

export const ACCEPTED_COVER_MIME_TYPES = new Set([
  'image/jpeg',
  'image/png',
  'image/webp',
  'image/gif',
  'image/bmp'
]);

export const COVER_ACCEPT_ATTR = 'image/jpeg,image/png,image/webp,image/gif,image/bmp';

export function validateCoverFile(file: Pick<File, 'size' | 'type'>): string | null {
  if (file.size > MAX_COVER_BYTES) {
    return 'Cover image must be 10 MB or smaller.';
  }
  if (file.type && !ACCEPTED_COVER_MIME_TYPES.has(file.type.toLowerCase())) {
    return 'Upload a JPG, PNG, WebP, GIF, or BMP image.';
  }
  return null;
}

export function toSongMetadataPatch(updated: UpdateSongMetadataResponse): Partial<ApiSong> {
  return {
    title: updated.title,
    artist: updated.artist,
    albumArtist: updated.albumArtist,
    album: updated.album,
    year: updated.year ?? null,
    trackNumber: updated.trackNumber ?? null,
    discNumber: updated.discNumber ?? null,
    genre: updated.genre,
    libraryBuildStatus: updated.libraryBuildStatus,
    hasCoverArt: updated.hasCoverArt,
    coverVersion: updated.coverVersion
  };
}

export function parsePositiveIntTag(raw: string, createError: () => Error): number | undefined {
  const trimmed = raw.trim();
  if (!trimmed) return undefined;
  const parsed = /^\d+$/.test(trimmed) ? Number.parseInt(trimmed, 10) : Number.NaN;
  if (!Number.isFinite(parsed) || parsed <= 0) throw createError();
  return parsed;
}

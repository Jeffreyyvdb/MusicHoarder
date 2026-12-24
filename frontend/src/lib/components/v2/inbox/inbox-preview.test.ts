import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DuplicateMember, QualitySongRow, ReviewQueueSong } from '#lib/api-client.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

const togglePreview = vi.fn<(song: PlayerSong) => Promise<void>>();
const coverUrlForSongId = vi.fn<(songId: number) => string | null>();

vi.mock('#lib/stores/inbox-preview.svelte.ts', () => ({
  inboxPreviewStore: {
    toggle: (song: PlayerSong) => togglePreview(song)
  }
}));

vi.mock('./song-cover', () => ({
  coverUrlForSongId: (songId: number) => coverUrlForSongId(songId)
}));

import {
  duplicateMemberToPlayerSong,
  extensionFromFileName,
  previewStatusForSong,
  qualityRowToPlayerSong,
  reviewSongToPlayerSong
} from './inbox-preview';

function makeReviewSong(overrides: Partial<ReviewQueueSong> = {}): ReviewQueueSong {
  return {
    id: 101,
    fileName: '01_track.flac',
    sourcePath: '/music/incoming/01_track.flac',
    extension: '.FLAC',
    fileSizeBytes: 28_400_000,
    title: 'Midnight City',
    artist: 'M83',
    albumArtist: 'M83',
    album: "Hurry Up, We're Dreaming",
    hasCoverArt: true,
    ...overrides
  } as ReviewQueueSong;
}

function makeDuplicateMember(overrides: Partial<DuplicateMember> = {}): DuplicateMember {
  return {
    id: 202,
    sourcePath: '/music/old/01_midnight_city.mp3',
    fileName: '01_midnight_city.mp3',
    extension: '.MP3',
    fileSizeBytes: 5_600_000,
    artist: 'M83',
    albumArtist: 'M83',
    album: "Hurry Up, We're Dreaming",
    title: 'Midnight City (Radio Edit)',
    isDuplicate: true,
    isBuilt: false,
    isKeeper: false,
    isPinned: false,
    confidence: 'confirmed',
    reasons: ['exact-fingerprint'],
    qualityScore: 100,
    ...overrides
  };
}

function makeQualityRow(overrides: Partial<QualitySongRow> = {}): QualitySongRow {
  return {
    songId: 303,
    fileName: 'mystery_track.OPUS',
    sourcePath: '/music/incoming/mystery_track.OPUS',
    artist: 'Boards of Canada',
    title: 'Roygbiv',
    album: 'Music Has the Right to Children',
    score: 35,
    verdict: 'Wrong',
    summary: 'Mismatched recording',
    issues: [],
    gradedAtUtc: '2026-12-01T00:00:00Z',
    bucket: 'flagged',
    ...overrides
  };
}

describe('inbox-preview', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    togglePreview.mockResolvedValue(undefined);
    coverUrlForSongId.mockImplementation((songId) => `/api/mh/songs/${songId}/cover`);
  });

  describe('extensionFromFileName', () => {
    it('extracts extensions from file names and paths', () => {
      expect(extensionFromFileName('01_midnight_city.mp3')).toBe('.mp3');
      expect(extensionFromFileName('M83 - Midnight City.FLAC')).toBe('.FLAC');
      expect(extensionFromFileName('/music/incoming/track.v2.opus')).toBe('.opus');
      expect(extensionFromFileName('C:\\music\\song.m4a')).toBe('.m4a');
    });

    it('returns null for missing, trailing-dot, or dotfile names', () => {
      expect(extensionFromFileName('track_without_ext')).toBeNull();
      expect(extensionFromFileName('.hidden')).toBeNull();
      expect(extensionFromFileName('trailing.')).toBeNull();
      expect(extensionFromFileName('')).toBeNull();
      expect(extensionFromFileName(null)).toBeNull();
    });
  });

  describe('reviewSongToPlayerSong', () => {
    it('falls back to originalTitle, fileName, originalArtist, and fileName extension when missing', () => {
      const withOriginal = reviewSongToPlayerSong(
        makeReviewSong({
          title: '   ',
          originalTitle: 'Original Title',
          artist: null,
          albumArtist: null,
          originalArtist: 'Original Artist',
          album: null,
          originalAlbum: 'Original Album',
          extension: null,
          fileName: 'fallback.ogg',
          hasCoverArt: false
        })
      );

      expect(withOriginal).toEqual({
        id: 101,
        title: 'Original Title',
        artist: 'Original Artist',
        streamUrl: '/api/mh/songs/101/stream',
        coverUrl: null,
        album: 'Original Album',
        format: 'ogg'
      });

      const withFileNameOnly = reviewSongToPlayerSong(
        makeReviewSong({
          title: null,
          originalTitle: null,
          artist: null,
          albumArtist: null,
          originalArtist: null,
          fileName: 'raw_rip.wma',
          extension: undefined
        })
      );

      expect(withFileNameOnly.title).toBe('raw_rip.wma');
      expect(withFileNameOnly.artist).toBe('Unknown Artist');
      expect(withFileNameOnly.format).toBe('wma');
    });
  });

  describe('duplicateMemberToPlayerSong', () => {
    it('falls back to fileName, albumArtist/Unknown Artist, and fileName extension', () => {
      coverUrlForSongId.mockReturnValueOnce(null);
      const song = duplicateMemberToPlayerSong(
        makeDuplicateMember({
          title: '',
          artist: null,
          albumArtist: null,
          album: '  ',
          extension: null,
          fileName: 'copy_two.aiff'
        })
      );

      expect(song).toEqual({
        id: 202,
        title: 'copy_two.aiff',
        artist: 'Unknown Artist',
        streamUrl: '/api/mh/songs/202/stream',
        coverUrl: null,
        album: null,
        format: 'aiff'
      });
    });
  });

  describe('qualityRowToPlayerSong', () => {
    it('falls back to fileName and Unknown Artist when metadata is missing', () => {
      const song = qualityRowToPlayerSong(
        makeQualityRow({
          title: null,
          artist: '  ',
          album: null,
          fileName: 'untagged_file'
        })
      );

      expect(song).toEqual({
        id: 303,
        title: 'untagged_file',
        artist: 'Unknown Artist',
        streamUrl: '/api/mh/songs/303/stream',
        coverUrl: '/api/mh/songs/303/cover',
        album: null,
        format: null
      });
    });
  });

  describe('previewStatusForSong and toggleInboxPreview', () => {
    it('maps previewStatusForSong to idle for non-matching songs and preserves active status for matches', () => {
      const song = duplicateMemberToPlayerSong(makeDuplicateMember());
      const other = duplicateMemberToPlayerSong(makeDuplicateMember({ id: 999 }));

      expect(previewStatusForSong(song, song, 'loading')).toBe('loading');
      expect(previewStatusForSong(song, song, 'playing')).toBe('playing');
      expect(previewStatusForSong(song, song, 'error')).toBe('error');
      expect(previewStatusForSong(song, song, 'idle')).toBe('idle');
      expect(previewStatusForSong(song, null, 'playing')).toBe('idle');
      expect(previewStatusForSong(song, other, 'playing')).toBe('idle');
      expect(
        previewStatusForSong(song, { ...song, streamUrl: '/api/mh/share/token/stream' }, 'error')
      ).toBe('idle');
    });
  });
});

import { describe, expect, it } from 'vitest';
import type { PlaylistImportMatchedTrack } from '#lib/api-client.ts';
import {
  MAX_M3U_FILE_BYTES,
  formatImportActionLabel,
  formatMatchReason,
  initialSelectedSongIds,
  orderedSelectedSongIds,
  toggleImportSelection,
  validatePlaylistImportFile
} from './playlist-import-state.ts';

function track(
  songId: number,
  matchReason: PlaylistImportMatchedTrack['matchReason'] = 'path'
): PlaylistImportMatchedTrack {
  return {
    songId,
    title: `Track ${songId}`,
    artist: 'Artist',
    durationSeconds: 200,
    matchReason,
    sourceIndex: songId
  };
}

describe('playlist-import-state', () => {
  it('validates file extension, emptiness, and 5 MB limit', () => {
    expect(validatePlaylistImportFile({ name: 'mix.m3u', size: 120 })).toBeNull();
    expect(validatePlaylistImportFile({ name: 'MIX.M3U8', size: 120 })).toBeNull();
    expect(validatePlaylistImportFile({ name: 'mix.txt', size: 120 })).toContain('.m3u');
    expect(validatePlaylistImportFile({ name: 'mix.m3u8', size: 0 })).toContain('empty');
    expect(
      validatePlaylistImportFile({ name: 'mix.m3u8', size: MAX_M3U_FILE_BYTES + 1 })
    ).toContain('5 MB');
  });

  it('formats match reasons for the preview list', () => {
    expect(formatMatchReason('path')).toBe('Path match');
    expect(formatMatchReason('filename')).toBe('Filename match');
    expect(formatMatchReason('metadata')).toBe('Tag match');
  });

  it('preserves matched source order when toggling track selection', () => {
    const matched = [track(30, 'path'), track(10, 'filename'), track(20, 'metadata')];
    let selected = initialSelectedSongIds(matched);
    expect(orderedSelectedSongIds(matched, selected)).toEqual([30, 10, 20]);

    selected = toggleImportSelection(selected, 10);
    expect(orderedSelectedSongIds(matched, selected)).toEqual([30, 20]);

    selected = toggleImportSelection(selected, 10);
    expect(orderedSelectedSongIds(matched, selected)).toEqual([30, 10, 20]);
  });

  it('formats the primary import CTA label', () => {
    expect(formatImportActionLabel(0)).toBe('Import');
    expect(formatImportActionLabel(1)).toBe('Import 1 Track');
    expect(formatImportActionLabel(14)).toBe('Import 14 Tracks');
  });
});

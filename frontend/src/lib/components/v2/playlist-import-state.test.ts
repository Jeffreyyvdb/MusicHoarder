import { describe, expect, it } from 'vitest';
import type { PlaylistImportPreview } from '#lib/api-client.ts';
import {
  MAX_LIST_FILE_BYTES,
  MAX_M3U_FILE_BYTES,
  formatImportActionLabel,
  importPlan,
  importResultLines,
  requestsByDefault,
  toggleImportExclusion,
  validatePlaylistImportFile
} from './playlist-import-state.ts';

function preview(patch: Partial<PlaylistImportPreview> = {}): PlaylistImportPreview {
  return {
    suggestedName: 'Mix',
    fileName: 'mix.csv',
    totalEntries: 0,
    duplicateCount: 0,
    skippedCount: 0,
    playlists: [],
    matched: [],
    matchedCount: 0,
    unmatched: [],
    unmatchedCount: 0,
    canRequest: true,
    requestCount: 0,
    alreadyRequestedCount: 0,
    leftOutCount: 0,
    ...patch
  };
}

describe('playlist-import-state', () => {
  it('takes list files in a browser, each within its own size limit', () => {
    for (const name of ['YourLibrary.json', 'list.CSV', 'mix.m3u', 'MIX.M3U8'])
      expect(validatePlaylistImportFile({ name, size: 120 }, false), name).toBeNull();
    expect(validatePlaylistImportFile({ name: 'mix.txt', size: 120 }, false)).toContain('.csv');
    expect(validatePlaylistImportFile({ name: 'mix.csv', size: 0 }, false)).toContain('empty');
    expect(
      validatePlaylistImportFile({ name: 'mix.m3u8', size: MAX_M3U_FILE_BYTES + 1 }, false)
    ).toContain('5 MB');
    expect(
      validatePlaylistImportFile({ name: 'mix.csv', size: MAX_M3U_FILE_BYTES + 1 }, false)
    ).toBeNull();
    expect(
      validatePlaylistImportFile({ name: 'mix.json', size: MAX_LIST_FILE_BYTES + 1 }, false)
    ).toContain('12 MB');
  });

  it('takes only playlist files in the iOS app', () => {
    expect(validatePlaylistImportFile({ name: 'mix.m3u', size: 120 }, true)).toBeNull();
    expect(validatePlaylistImportFile({ name: 'list.csv', size: 120 }, true)).toContain('.m3u');
    expect(validatePlaylistImportFile({ name: 'a.json', size: 120 }, true)).toContain('.m3u');
  });

  it('toggles which rows are left out', () => {
    const once = toggleImportExclusion(new Set(), 3);
    expect([...once]).toEqual([3]);
    expect([...toggleImportExclusion(once, 3)]).toEqual([]);
  });

  it('formats the primary import CTA label', () => {
    expect(formatImportActionLabel(0)).toBe('Import');
    expect(formatImportActionLabel(1)).toBe('Import 1 Track');
    expect(formatImportActionLabel(14)).toBe('Import 14 Tracks');
  });

  it('without requests, needs a song of the library on a playlist', () => {
    expect(importPlan(preview({ matchedCount: 2 }), 0, false)).toMatchObject({
      canImport: true,
      actionLabel: 'Import 2 Tracks'
    });
    expect(importPlan(preview({ matchedCount: 2 }), 2, false).canImport).toBe(false);
    expect(importPlan(preview({ suggestedName: null, matchedCount: 2 }), 0, false)).toMatchObject({
      canImport: false,
      makesPlaylist: false
    });
    const named = [{ name: 'Road', trackCount: 3, matchedCount: 1 }];
    expect(
      importPlan(preview({ suggestedName: null, playlists: named, matchedCount: 1 }), 0, false)
        .canImport
    ).toBe(true);
  });

  it('with requests, offers what the quota has room for', () => {
    expect(
      importPlan(preview({ suggestedName: null, requestCount: 40, leftOutCount: 5 }), 0, true)
    ).toMatchObject({ canImport: true, actionLabel: 'Import' });
    // Quota full and no playlist to fill: nothing would happen.
    expect(
      importPlan(preview({ suggestedName: null, leftOutCount: 5, matchedCount: 3 }), 0, true)
        .canImport
    ).toBe(false);
    expect(importPlan(preview({ alreadyRequestedCount: 2 }), 0, true).canImport).toBe(true);
  });

  it('says why there is nothing to import when the missing songs are asked for', () => {
    const why = (patch: Partial<PlaylistImportPreview>, excluded = 0) =>
      importPlan(preview(patch), excluded, true).nothingToRequest;
    expect(why({ suggestedName: null, matchedCount: 3, alreadyRequestedCount: 1 })).toBe(
      'Every song in this file is already in your library or requested.'
    );
    expect(why({ unmatchedCount: 2 })).toContain('no artist and title');
    expect(why({ matchedCount: 1 }, 1)).toBe('Select at least one song.');
    // The limit has its own line, and an import that does something needs none.
    expect(why({ leftOutCount: 5 })).toBeNull();
    expect(why({ matchedCount: 1 })).toBeNull();
  });

  it('says what an import did and what the quota left for later', () => {
    const lines = importResultLines({
      playlistIds: [1, 2, 3],
      createdPlaylists: 1,
      inLibrary: 1,
      requested: 40,
      alreadyRequested: 0,
      leftOut: 5
    });
    expect(lines).toEqual([
      '40 songs requested.',
      '1 song already in your library.',
      '1 playlist created.',
      '2 playlists updated.',
      'Your limit left 5 songs out. Import the same file again later to add the rest.'
    ]);
    expect(
      importResultLines({
        playlistIds: [],
        createdPlaylists: 0,
        inLibrary: 0,
        requested: 0,
        alreadyRequested: 0,
        leftOut: 0
      })
    ).toEqual(['Nothing new to add.']);
  });
});

describe('requestsByDefault', () => {
  it('leaves an M3U to what the library has until the person asks for more', () => {
    expect(requestsByDefault({ name: 'Mix.M3U8' })).toBe(false);
    expect(requestsByDefault({ name: 'mix.csv' })).toBe(true);
    expect(requestsByDefault({ name: 'Playlist1.json' })).toBe(true);
  });
});

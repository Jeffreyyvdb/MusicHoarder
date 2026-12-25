import { describe, expect, it, vi } from 'vitest';
import type { PlaylistImportMatchedTrack, PlaylistImportPreview } from '#lib/api-client.ts';
import { playlistImportBulkSelectionAnnouncement } from '#lib/announcements.ts';
import {
  MAX_LIST_FILE_BYTES,
  MAX_M3U_FILE_BYTES,
  areAllImportTracksSelected,
  clearImportExclusions,
  countSelectedImportTracks,
  createPlaylistImportPreviewController,
  excludeAllImportTracks,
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

function matchedTrack(sourceIndex: number, songId = sourceIndex + 100): PlaylistImportMatchedTrack {
  return {
    songId,
    title: `Track ${sourceIndex}`,
    artist: `Artist ${sourceIndex}`,
    album: null,
    durationSeconds: 200,
    matchReason: 'path',
    sourceIndex
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((resolvePromise, rejectPromise) => {
    resolve = resolvePromise;
    reject = rejectPromise;
  });
  return { promise, resolve, reject };
}

describe('bulk selection helpers', () => {
  it('deselects and re-selects all matched tracks while tracking selection counts', () => {
    const tracks = [matchedTrack(0), matchedTrack(1), matchedTrack(2)];
    const initial = clearImportExclusions();
    expect(areAllImportTracksSelected(tracks, initial)).toBe(true);
    expect(countSelectedImportTracks(tracks.length, initial.size)).toBe(3);

    const allExcluded = excludeAllImportTracks(tracks);
    expect([...allExcluded]).toEqual([0, 1, 2]);
    expect(areAllImportTracksSelected(tracks, allExcluded)).toBe(false);
    expect(countSelectedImportTracks(tracks.length, allExcluded.size)).toBe(0);
    expect(importPlan(preview({ matchedCount: 3 }), allExcluded.size, false).canImport).toBe(false);

    // Selecting one track leaves partial selection (still shows "Select all").
    const oneSelected = toggleImportExclusion(allExcluded, 1);
    expect(areAllImportTracksSelected(tracks, oneSelected)).toBe(false);
    expect(countSelectedImportTracks(tracks.length, oneSelected.size)).toBe(1);

    // Restoring all matched tracks clears exclusions and re-enables import.
    const restored = clearImportExclusions();
    expect(areAllImportTracksSelected(tracks, restored)).toBe(true);
    expect(countSelectedImportTracks(tracks.length, restored.size)).toBe(3);
    expect(importPlan(preview({ matchedCount: 3 }), restored.size, false)).toMatchObject({
      canImport: true,
      actionLabel: 'Import 3 Tracks'
    });
  });

  it('handles empty matched lists and playlists up to 2,000 tracks', () => {
    expect(areAllImportTracksSelected([], new Set())).toBe(false);
    expect(countSelectedImportTracks(0, 0)).toBe(0);

    const largeList = Array.from({ length: 2_000 }, (_, index) => matchedTrack(index));
    const allExcluded = excludeAllImportTracks(largeList);
    expect(allExcluded.size).toBe(2_000);
    expect(countSelectedImportTracks(2_000, allExcluded.size)).toBe(0);
    expect(areAllImportTracksSelected(largeList, allExcluded)).toBe(false);

    const restored = clearImportExclusions();
    expect(countSelectedImportTracks(2_000, restored.size)).toBe(2_000);
    expect(areAllImportTracksSelected(largeList, restored)).toBe(true);
  });

  it('formats polite bulk selection announcements', () => {
    expect(playlistImportBulkSelectionAnnouncement(0, 14)).toBe('All matched tracks deselected.');
    expect(playlistImportBulkSelectionAnnouncement(1, 1)).toBe('All 1 matched track selected.');
    expect(playlistImportBulkSelectionAnnouncement(14, 14)).toBe('All 14 matched tracks selected.');
    expect(playlistImportBulkSelectionAnnouncement(5, 14)).toBe('5 of 14 matched tracks selected.');
  });
});

describe('createPlaylistImportPreviewController', () => {
  function createHarness() {
    const state = {
      open: true,
      parsing: false,
      error: null as string | null,
      file: null as File | null,
      request: true,
      preview: null as PlaylistImportPreview | null,
      playlistName: '',
      excluded: new Set<number>()
    };
    const announcements: string[] = [];
    const focusMoves: boolean[] = [];
    const signals: AbortSignal[] = [];
    const previewImport = vi.fn(
      (_file: File, signal: AbortSignal): Promise<PlaylistImportPreview> => {
        signals.push(signal);
        return Promise.resolve(preview());
      }
    );

    const controller = createPlaylistImportPreviewController({
      m3uOnly: false,
      isOpen: () => state.open,
      setParsing: (value) => {
        state.parsing = value;
      },
      setError: (value) => {
        state.error = value;
      },
      setFile: (value) => {
        state.file = value;
      },
      setRequest: (value) => {
        state.request = value;
      },
      setPreview: (value) => {
        state.preview = value;
      },
      setPlaylistName: (value) => {
        state.playlistName = value;
      },
      setExcluded: (value) => {
        state.excluded = value;
      },
      announce: (message) => {
        announcements.push(message);
      },
      previewImport,
      captureFocusHandoff: () => ({
        moveAfterTick: (succeeded) => {
          focusMoves.push(succeeded);
        }
      })
    });

    return { state, announcements, focusMoves, signals, previewImport, controller };
  }

  it('aborts the fetch signal and discards late responses when closed during preview', async () => {
    const pendingReq = deferred<PlaylistImportPreview>();
    const { state, announcements, focusMoves, signals, previewImport, controller } =
      createHarness();
    previewImport.mockImplementationOnce((_file, signal) => {
      signals.push(signal);
      return pendingReq.promise;
    });

    const firstFile = new File(['#EXTM3U\n/a.flac\n'], 'slow.m3u8');
    const pending = controller.processFile(firstFile);

    expect(state.parsing).toBe(true);
    expect(signals).toHaveLength(1);
    expect(signals[0].aborted).toBe(false);
    expect(announcements).toEqual(['Reading the file…']);

    // Sheet closes while preview is still pending.
    state.open = false;
    controller.cancel();
    expect(signals[0].aborted).toBe(true);
    expect(state.parsing).toBe(false);

    // Sheet reopens cleanly; stale response resolves afterward.
    state.open = true;
    pendingReq.resolve(
      preview({ suggestedName: 'Stale Playlist', fileName: 'slow.m3u8', matchedCount: 5 })
    );
    await pending;

    expect(state.preview).toBeNull();
    expect(state.file).toBeNull();
    expect(state.playlistName).toBe('');
    expect(state.error).toBeNull();
    expect(state.parsing).toBe(false);
    expect(announcements).toEqual(['Reading the file…']);
    expect(focusMoves).toEqual([]);
  });

  it('aborts the first preview and keeps only the second when picking a replacement file', async () => {
    const firstReq = deferred<PlaylistImportPreview>();
    const secondReq = deferred<PlaylistImportPreview>();
    const { state, announcements, focusMoves, signals, previewImport, controller } =
      createHarness();
    previewImport
      .mockImplementationOnce((_file, signal) => {
        signals.push(signal);
        return firstReq.promise;
      })
      .mockImplementationOnce((_file, signal) => {
        signals.push(signal);
        return secondReq.promise;
      });

    const firstFile = new File(['#EXTM3U\n/a.flac\n'], 'first.m3u8');
    const secondFile = new File(['#EXTM3U\n/b.flac\n'], 'second.m3u8');

    const firstPending = controller.processFile(firstFile);
    const secondPending = controller.processFile(secondFile);

    expect(signals).toHaveLength(2);
    expect(signals[0].aborted).toBe(true);
    expect(signals[1].aborted).toBe(false);
    expect(state.parsing).toBe(true);

    // First request fails late — must not clear parsing or paint an error.
    firstReq.reject(new Error('First preview failed'));
    await firstPending;
    expect(state.parsing).toBe(true);
    expect(state.error).toBeNull();
    expect(state.preview).toBeNull();
    expect(focusMoves).toEqual([]);

    const secondPreview = preview({
      suggestedName: 'Second Playlist',
      fileName: 'second.m3u8',
      matchedCount: 2,
      matched: [matchedTrack(0), matchedTrack(1)]
    });
    secondReq.resolve(secondPreview);
    await secondPending;

    expect(state.parsing).toBe(false);
    expect(state.file).toBe(secondFile);
    expect(state.preview).toEqual(secondPreview);
    expect(state.playlistName).toBe('Second Playlist');
    expect(state.request).toBe(false);
    expect(state.excluded.size).toBe(0);
    expect(announcements).toEqual([
      'Reading the file…',
      'Reading the file…',
      '2 of 2 tracks matched your library'
    ]);
    expect(focusMoves).toEqual([true]);
  });

  it('discards results and focus handoffs if the sheet is no longer open when preview resolves', async () => {
    const pendingReq = deferred<PlaylistImportPreview>();
    const { state, announcements, focusMoves, previewImport, controller } = createHarness();
    previewImport.mockReturnValueOnce(pendingReq.promise);

    const file = new File(['#EXTM3U\n/a.flac\n'], 'mix.m3u8');
    const pending = controller.processFile(file);

    state.open = false;
    pendingReq.resolve(preview({ suggestedName: 'Late Mix', matchedCount: 1 }));
    await pending;

    expect(state.preview).toBeNull();
    expect(state.playlistName).toBe('');
    expect(state.parsing).toBe(false);
    expect(announcements).toEqual(['Reading the file…']);
    expect(focusMoves).toEqual([]);
  });
});

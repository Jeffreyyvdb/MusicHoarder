import { describe, expect, it } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { DownloadFailure, DownloadLibrary } from '#lib/native/downloads.ts';
import {
  DOWNLOAD_RING_CIRCUMFERENCE,
  collectionMarks,
  downloadRingMetrics,
  formatSongCount,
  LARGE_DOWNLOAD_BYTES,
  needsSizeCheck,
  planDownload,
  libraryFailures,
  summarizeCollectionFailures,
  summarizeLibraryFailures
} from '#lib/download-status.ts';

const song = (id: number) => ({ id, title: `Song ${id}` }) as ApiSong;

function makeLibrary(
  entries: {
    id: number;
    state: 'waiting' | 'ready' | 'failed';
    failure?: DownloadFailure | null;
  }[],
  collectionSongIds?: number[]
): DownloadLibrary {
  return {
    songs: new Map(
      entries.map((entry) => [
        entry.id,
        {
          state: entry.state,
          failure: entry.failure ?? null,
          bytes: null,
          title: '',
          artist: '',
          album: ''
        }
      ])
    ),
    collections: [
      {
        id: 'album:1',
        title: 'In Rainbows',
        subtitle: '',
        songIds: collectionSongIds ?? entries.map((entry) => entry.id)
      }
    ],
    bytes: 0,
    waitsForWifi: false
  };
}

describe('download-status', () => {
  it('groups collection failures in priority order and tracks unfetched songs', () => {
    const songs = [song(1), song(2), song(3), song(4), song(5)];
    const library = makeLibrary(
      [
        { id: 1, state: 'ready' },
        { id: 2, state: 'failed', failure: 'network' },
        { id: 3, state: 'failed', failure: 'space' },
        { id: 4, state: 'failed', failure: 'auth' }
      ],
      [1, 2, 3, 4]
    );

    const summary = summarizeCollectionFailures('album:1', songs, library);
    expect(summary.failedCount).toBe(3);
    expect(summary.unfetchedCount).toBe(1);
    expect(summary.hasSpaceFailure).toBe(true);
    expect(summary.hasAuthFailure).toBe(true);
    expect(summary.authOnly).toBe(false);
    expect(summary.groups.map((group) => [group.reason, group.count])).toEqual([
      ['space', 1],
      ['auth', 1],
      ['network', 1]
    ]);
  });

  it('detects auth-only failures when no other failures or unfetched songs exist', () => {
    const songs = [song(1), song(2)];
    const library = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'auth' }
    ]);

    const summary = summarizeCollectionFailures('album:1', songs, library);
    expect(summary.authOnly).toBe(true);
    expect(summary.groups[0]?.title).toBe('Sign in again to continue');
  });

  it('groups every failed song on the phone, most actionable first', () => {
    const library = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'network' },
      { id: 3, state: 'failed', failure: 'network' },
      { id: 4, state: 'failed', failure: 'space' },
      { id: 5, state: 'failed' }
    ]);
    expect(libraryFailures(library).map((group) => [group.reason, group.count])).toEqual([
      ['space', 1],
      ['network', 2],
      ['unknown', 1]
    ]);
    expect(libraryFailures(makeLibrary([{ id: 1, state: 'ready' }]))).toEqual([]);
  });

  it('marks a collection as downloaded only when every one of its songs is', () => {
    const mark = (library: DownloadLibrary) => collectionMarks(library).get('album:1');
    const ready = { id: 1, state: 'ready' } as const;
    const waiting = { id: 2, state: 'waiting' } as const;
    const failed = { id: 3, state: 'failed' } as const;
    expect(mark(makeLibrary([ready]))).toBe('ready');
    expect(mark(makeLibrary([ready, failed]))).toBe('failed');
    expect(mark(makeLibrary([failed, waiting]))).toBe('waiting');
    expect(mark({ ...makeLibrary([ready, waiting]), waitsForWifi: true })).toBe('waiting-wifi');
    expect(mark(makeLibrary([ready], [1, 99]))).toBe('failed');
  });

  it('computes clamped determinate progress ring metrics', () => {
    expect(downloadRingMetrics(0, 10)).toEqual({
      progress: 0,
      dashOffset: DOWNLOAD_RING_CIRCUMFERENCE
    });
    expect(downloadRingMetrics(5, 10)).toEqual({
      progress: 0.5,
      dashOffset: DOWNLOAD_RING_CIRCUMFERENCE * 0.5
    });
    expect(downloadRingMetrics(10, 10)).toEqual({
      progress: 1,
      dashOffset: 0
    });
    expect(downloadRingMetrics(0, 0).progress).toBe(0);
  });

  it('formats singular and plural song counts', () => {
    expect(formatSongCount(1)).toBe('1 song');
    expect(formatSongCount(4)).toBe('4 songs');
  });

  it('says a file could not be saved instead of calling a phone with room full', () => {
    const library = makeLibrary([{ id: 1, state: 'failed', failure: 'device' }]);
    const summary = summarizeCollectionFailures('album:1', [{ id: 1 } as ApiSong], library);
    expect(summary.hasSpaceFailure).toBe(false);
    expect(summary.groups[0]?.title).toBe('Couldn’t save on this phone');
    expect(summary.groups[0]?.shortReason).toBe('Couldn’t save on this phone');
    expect(summary.groups[0]?.detail).toContain('your phone has space left');
  });

  it('uses platform-neutral phone copy for storage failures', () => {
    const library = makeLibrary([{ id: 1, state: 'failed', failure: 'space' }]);
    const summary = summarizeCollectionFailures('album:1', [{ id: 1 } as ApiSong], library);
    expect(summary.hasSpaceFailure).toBe(true);
    expect(summary.groups[0]?.title).toBe('Not enough space on this phone');
    expect(summary.groups[0]?.shortReason).toBe('Not enough space on this phone');
    expect(summary.groups[0]?.detail).toContain('Free up space on your phone');
  });

  it('plans only the songs that are not on the phone yet', () => {
    const library = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'network' }
    ]);
    const songs = [1, 2, 3].map((id) => ({ id }) as ApiSong);
    const plan = planDownload(songs, library, (each) => each.length * 100);
    expect(plan.songs.map((song) => song.id)).toEqual([2, 3]);
    expect(plan.bytes).toBe(200);
  });

  it('asks first for a big download, or one that does not fit', () => {
    const album = 300 * 1024 ** 2;
    expect(needsSizeCheck(album, null)).toBe(false);
    expect(needsSizeCheck(album, album * 10)).toBe(false);
    expect(needsSizeCheck(album, album - 1)).toBe(true);
    expect(needsSizeCheck(LARGE_DOWNLOAD_BYTES, null)).toBe(true);
  });

  it('separates retryableCount, goneCount, and goneSongIds in collection summaries', () => {
    const songs = [song(1), song(2), song(3), song(4), song(5)];
    const library = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'space' },
      { id: 3, state: 'failed', failure: 'network' },
      { id: 4, state: 'failed', failure: 'gone' },
      { id: 5, state: 'failed', failure: 'gone' }
    ]);

    const summary = summarizeCollectionFailures('album:1', songs, library);
    expect(summary.failedCount).toBe(4);
    expect(summary.retryableCount).toBe(2);
    expect(summary.goneCount).toBe(2);
    expect(summary.goneSongIds).toEqual([4, 5]);
    expect(summary.hasSpaceFailure).toBe(true);
  });

  it('summarizes library failures with retryableSongIds, goneSongIds, and goneOnly', () => {
    const mixed = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'space' },
      { id: 3, state: 'failed', failure: 'network' },
      { id: 4, state: 'failed', failure: 'gone' }
    ]);
    const mixedSummary = summarizeLibraryFailures(mixed);
    expect(mixedSummary.failedCount).toBe(3);
    expect(mixedSummary.retryableCount).toBe(2);
    expect(mixedSummary.goneCount).toBe(1);
    expect(mixedSummary.retryableSongIds).toEqual([2, 3]);
    expect(mixedSummary.goneSongIds).toEqual([4]);
    expect(mixedSummary.hasSpaceFailure).toBe(true);
    expect(mixedSummary.goneOnly).toBe(false);

    const goneOnlyLibrary = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'gone' },
      { id: 3, state: 'failed', failure: 'gone' }
    ]);
    const goneOnlySummary = summarizeLibraryFailures(goneOnlyLibrary);
    expect(goneOnlySummary.failedCount).toBe(2);
    expect(goneOnlySummary.retryableCount).toBe(0);
    expect(goneOnlySummary.goneCount).toBe(2);
    expect(goneOnlySummary.retryableSongIds).toEqual([]);
    expect(goneOnlySummary.goneSongIds).toEqual([2, 3]);
    expect(goneOnlySummary.hasSpaceFailure).toBe(false);
    expect(goneOnlySummary.goneOnly).toBe(true);
  });
});

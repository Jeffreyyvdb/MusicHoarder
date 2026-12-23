import { describe, expect, it } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { DownloadFailure, DownloadLibrary } from '#lib/native/downloads.ts';
import {
  DOWNLOAD_RING_CIRCUMFERENCE,
  dominantLibraryFailure,
  downloadFailureCopy,
  downloadRingMetrics,
  formatSongCount,
  LARGE_DOWNLOAD_BYTES,
  needsSizeCheck,
  planDownload,
  summarizeCollectionFailures,
  type DownloadFailureKey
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
  it('provides plain-language copy for every failure type without HTTP codes or raw enum names', () => {
    const reasons: DownloadFailureKey[] = ['space', 'auth', 'gone', 'server', 'network', 'unknown'];
    for (const reason of reasons) {
      const copy = downloadFailureCopy(reason);
      const texts = [copy.title, copy.shortReason, copy.detail(1), copy.detail(3)];
      for (const text of texts) {
        expect(text.length).toBeGreaterThan(0);
        expect(text).not.toMatch(/\b(401|403|404|429|500|502|503)\b/);
        expect(text).not.toMatch(/\b(auth|gone|ENOSPC|URLError)\b/);
      }
    }
  });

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

  it('summarizes the dominant failure reason across the library', () => {
    const library = makeLibrary([
      { id: 1, state: 'ready' },
      { id: 2, state: 'failed', failure: 'server' },
      { id: 3, state: 'failed', failure: 'network' },
      { id: 4, state: 'failed', failure: 'network' }
    ]);

    const dominant = dominantLibraryFailure(library);
    expect(dominant).toEqual({
      reason: 'network',
      count: 2,
      totalFailed: 3,
      shortReason: 'Connection interrupted'
    });
  });

  it('breaks dominant failure ties by priority order', () => {
    const library = makeLibrary([
      { id: 1, state: 'failed', failure: 'server' },
      { id: 2, state: 'failed', failure: 'space' }
    ]);

    expect(dominantLibraryFailure(library)?.reason).toBe('space');
  });

  it('returns null dominant failure when no songs failed', () => {
    const library = makeLibrary([{ id: 1, state: 'ready' }]);
    expect(dominantLibraryFailure(library)).toBeNull();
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
    expect(summary.groups[0]?.title).toBe('Couldn’t save on this iPhone');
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
});

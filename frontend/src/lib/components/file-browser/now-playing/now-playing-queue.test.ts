import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { offlineStore } from '#lib/stores/offline.svelte.ts';
import type { PlayerSong, RepeatMode } from '#lib/stores/player.svelte.ts';
import {
  collectQueuePlaylistSongIds,
  formatSaveQueueDescription,
  hasSaveableQueueSong,
  MAX_PLAYLIST_SONGS_PER_REQUEST
} from './queue-row-actions.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/state', () => ({
  page: { url: new URL('http://localhost/'), data: {} },
  updated: { current: false }
}));

interface MockPlayerState {
  currentSong: PlayerSong | null;
  upNext: PlayerSong[];
  repeat: RepeatMode;
  repeatLoop: PlayerSong[];
  queueEditable: boolean;
}

const mockState: MockPlayerState = {
  currentSong: null,
  upNext: [],
  repeat: 'off',
  repeatLoop: [],
  queueEditable: true
};

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    get currentSong() {
      return mockState.currentSong;
    },
    get upNext() {
      return mockState.upNext;
    },
    get upNextLength() {
      return mockState.upNext.length;
    },
    upNextSlice(limit: number) {
      return limit <= 0 ? [] : mockState.upNext.slice(0, limit);
    },
    get repeat() {
      return mockState.repeat;
    },
    get repeatLoop() {
      return mockState.repeatLoop;
    },
    get repeatLoopLength() {
      return mockState.repeatLoop.length;
    },
    repeatLoopSlice(limit: number) {
      return limit <= 0 ? [] : mockState.repeatLoop.slice(0, limit);
    },
    upNextAddedFrom: 0,
    upNextAdded: 0,
    get queueEditable() {
      return mockState.queueEditable;
    },
    moveInQueue: vi.fn(),
    removeFromQueue: vi.fn(),
    restoreRemovedFromQueue: vi.fn(),
    clearAddedToQueue: vi.fn(() => []),
    restoreAddedToQueue: vi.fn(() => false),
    skipToInQueue: vi.fn(),
    skipToRepeatLoop: vi.fn()
  }
}));

const { default: NowPlayingQueue } = await import('./NowPlayingQueue.svelte');

function makeSong(id: number, title = `Track ${id}`): PlayerSong {
  return {
    id,
    title,
    artist: 'The Band',
    album: 'Nightscapes',
    coverUrl: null,
    streamUrl: `/api/songs/${id}/stream`
  };
}

function renderQueue(options: { wide?: boolean; onSaveAsPlaylist?: () => void } = {}): string {
  return render(NowPlayingQueue, { props: { wide: false, ...options } }).body;
}

function makeCatalogSong(deezerId: string, title = `Catalog ${deezerId}`): PlayerSong {
  return {
    id: -Number(deezerId),
    title,
    artist: 'Catalog Artist',
    album: 'Catalog Album',
    coverUrl: null,
    streamUrl: `/api/catalog/${deezerId}/stream`,
    catalogId: deezerId
  };
}

describe('NowPlayingQueue repeat states', () => {
  beforeEach(() => {
    offlineStore.disconnect(false);
    mockState.currentSong = makeSong(6, 'Midnight Drive');
    mockState.upNext = [];
    mockState.repeat = 'off';
    mockState.repeatLoop = [];
    mockState.queueEditable = true;
  });

  afterEach(() => {
    offlineStore.disconnect(false);
  });

  it('shows "Nothing up next" on the last track when Repeat is off', () => {
    const body = renderQueue();
    expect(body).toContain('Now playing');
    expect(body).toContain('Midnight Drive');
    expect(body).toContain('Nothing up next');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Repeating this song');
  });

  it('shows read-only "Repeating from start" and hides "Nothing up next" on the last track under Repeat All', () => {
    mockState.repeat = 'all';
    mockState.repeatLoop = [
      makeSong(1, 'City Lights'),
      makeSong(2, 'Neon Rain'),
      makeSong(3, 'Silver Highway')
    ];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body).toMatch(/<h3\b[^>]*>[\s\S]*Repeating from start[\s\S]*<\/h3>/);
    expect(body).toContain('aria-label="Repeating from start"');
    expect(body).toContain('City Lights');
    expect(body).toContain('Neon Rain');
    expect(body).toContain('Silver Highway');
    // Loop preview rows are read-only: no drag handles or queue row menus.
    expect(body).not.toContain('data-queue-handle=');
    expect(body).not.toContain('data-queue-menu=');
  });

  it('shows editable "Up next" rows before read-only "Repeating from start" rows mid-queue under Repeat All', () => {
    mockState.repeat = 'all';
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];
    mockState.repeatLoop = [makeSong(1, 'City Lights'), makeSong(2, 'Neon Rain')];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body.indexOf('Up next')).toBeLessThan(body.indexOf('Repeating from start'));
    // Editable row has handle, loop preview rows do not.
    expect(body.match(/data-queue-handle=/g) ?? []).toHaveLength(1);
    expect(body).toContain('Dawn Chorus');
    expect(body).toContain('City Lights');
  });

  it('shows the single track under "Repeating from start" on a one-track queue with Repeat All', () => {
    mockState.currentSong = makeSong(1, 'Solo Track');
    mockState.repeat = 'all';
    mockState.repeatLoop = [makeSong(1, 'Solo Track')];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body).toContain('Repeating from start');
    expect(body).toContain('Play Solo Track by The Band now');
  });

  it('paginates long Repeat All loop previews with "Show more"', () => {
    mockState.repeat = 'all';
    mockState.repeatLoop = Array.from({ length: 120 }, (_, i) => makeSong(i + 1));

    const body = renderQueue();
    expect(body).toContain('Repeating from start');
    expect(body).toContain('and 20 more songs');
    expect(body).toContain('Show more');
  });

  it('shows the Repeat One cue inside "Now playing" and hides "Nothing up next" when upNext is empty', () => {
    mockState.repeat = 'one';
    mockState.upNext = [];

    const body = renderQueue();
    expect(body).toContain('Now playing');
    expect(body).toContain('Repeating this song');
    expect(body).not.toContain('Nothing up next');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Plays after repeat ends');
  });

  it('clarifies that remaining upcoming tracks play after Repeat One turns off', () => {
    mockState.repeat = 'one';
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];

    const body = renderQueue();
    expect(body).toContain('Repeating this song');
    expect(body).toContain('Up next');
    expect(body).toContain('Plays after repeat ends');
    expect(body).toContain('Dawn Chorus');
  });

  it('preserves the remote-session empty state when playing on another device', () => {
    mockState.repeat = 'off';
    mockState.repeatLoop = [];
    mockState.upNext = [];
    mockState.queueEditable = false;

    const body = renderQueue();
    expect(body).toContain('Nothing up next');
    expect(body).toContain('This music is playing on another device, and its queue is there.');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Repeating this song');
  });
});

describe('collectQueuePlaylistSongIds', () => {
  it('preserves playback order across currentSong and upNext while deduplicating IDs', () => {
    const result = collectQueuePlaylistSongIds(makeSong(10), [
      makeSong(20),
      makeSong(10),
      makeSong(30),
      makeSong(20),
      makeSong(40)
    ]);

    expect(result).toEqual({
      songIds: [10, 20, 30, 40],
      skippedCount: 0,
      truncatedCount: 0
    });
  });

  it('excludes catalog tracks, negative catalog IDs, and unhydrated standIn items', () => {
    const negativeOnly: PlayerSong = { ...makeSong(-99), id: -99 };
    const standIn: PlayerSong = { ...makeSong(55), standIn: true };

    const result = collectQueuePlaylistSongIds(makeCatalogSong('12345'), [
      makeSong(1),
      negativeOnly,
      standIn,
      makeSong(2),
      makeCatalogSong('67890')
    ]);

    expect(result).toEqual({
      songIds: [1, 2],
      skippedCount: 4,
      truncatedCount: 0
    });
  });

  it('caps collected songIds at 1000 items and reports truncatedCount for excess unique tracks', () => {
    const upNext = Array.from({ length: MAX_PLAYLIST_SONGS_PER_REQUEST + 25 }, (_, i) =>
      makeSong(i + 2)
    );
    // Add a duplicate past the cap to verify duplicates are not counted as truncated.
    upNext.push(makeSong(1));

    const result = collectQueuePlaylistSongIds(makeSong(1), upNext);

    expect(result.songIds).toHaveLength(MAX_PLAYLIST_SONGS_PER_REQUEST);
    expect(result.songIds[0]).toBe(1);
    expect(result.songIds[MAX_PLAYLIST_SONGS_PER_REQUEST - 1]).toBe(MAX_PLAYLIST_SONGS_PER_REQUEST);
    expect(result.skippedCount).toBe(0);
    expect(result.truncatedCount).toBe(26);
  });

  it('returns empty songIds when the queue is empty or contains only catalog tracks', () => {
    expect(collectQueuePlaylistSongIds(null, [])).toEqual({
      songIds: [],
      skippedCount: 0,
      truncatedCount: 0
    });
    expect(collectQueuePlaylistSongIds(makeCatalogSong('111'), [makeCatalogSong('222')])).toEqual({
      songIds: [],
      skippedCount: 2,
      truncatedCount: 0
    });
  });

  it('hasSaveableQueueSong short-circuits on a library currentSong and falls back to upNext', () => {
    const getUpNext = vi.fn(() => [makeSong(2)]);
    expect(hasSaveableQueueSong(makeSong(1), getUpNext)).toBe(true);
    expect(getUpNext).not.toHaveBeenCalled();

    expect(hasSaveableQueueSong(makeCatalogSong('111'), () => [makeSong(2)])).toBe(true);
    expect(hasSaveableQueueSong(makeCatalogSong('111'), () => [makeCatalogSong('222')])).toBe(
      false
    );
  });

  it('formats sheet descriptions for normal, skipped, and truncated selections', () => {
    expect(formatSaveQueueDescription({ songIds: [1], skippedCount: 0, truncatedCount: 0 })).toBe(
      '1 song from your current queue will be saved in order.'
    );
    expect(
      formatSaveQueueDescription({ songIds: [1, 2], skippedCount: 1, truncatedCount: 0 })
    ).toBe('2 songs from your current queue will be saved in order (1 non-library track skipped).');
    expect(
      formatSaveQueueDescription({
        songIds: Array.from({ length: 1000 }, (_, i) => i + 1),
        skippedCount: 2,
        truncatedCount: 5
      })
    ).toBe(
      'First 1,000 songs from your current queue will be saved in order (5 more over the 1,000-song limit, 2 non-library tracks skipped).'
    );
  });
});

describe('NowPlayingQueue Save as playlist visibility', () => {
  beforeEach(() => {
    offlineStore.disconnect(false);
    mockState.currentSong = makeSong(6, 'Midnight Drive');
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];
    mockState.repeat = 'off';
    mockState.repeatLoop = [];
    mockState.queueEditable = true;
  });

  afterEach(() => {
    offlineStore.disconnect(false);
  });

  it('shows Save as playlist when online, editable, and saveable library songs exist', () => {
    const body = renderQueue({ onSaveAsPlaylist: vi.fn() });
    expect(body).toContain('Save as playlist');
  });

  it('hides Save as playlist when onSaveAsPlaylist is omitted', () => {
    const body = renderQueue();
    expect(body).not.toContain('Save as playlist');
  });

  it('hides Save as playlist when offline', () => {
    offlineStore.disconnect(true);
    const body = renderQueue({ onSaveAsPlaylist: vi.fn() });
    expect(body).not.toContain('Save as playlist');
  });

  it('hides Save as playlist on a remote Connect session', () => {
    mockState.queueEditable = false;
    const body = renderQueue({ onSaveAsPlaylist: vi.fn() });
    expect(body).not.toContain('Save as playlist');
  });

  it('hides Save as playlist when the queue contains only catalog tracks', () => {
    mockState.currentSong = makeCatalogSong('101');
    mockState.upNext = [makeCatalogSong('102')];
    const body = renderQueue({ onSaveAsPlaylist: vi.fn() });
    expect(body).not.toContain('Save as playlist');
  });

  it('keeps Save as playlist visible when currentSong is a catalog track but upNext has a library song', () => {
    mockState.currentSong = makeCatalogSong('101');
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];
    const body = renderQueue({ onSaveAsPlaylist: vi.fn() });
    expect(body).toContain('Save as playlist');
  });
});

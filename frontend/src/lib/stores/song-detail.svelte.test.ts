import { beforeEach, describe, expect, it, vi } from 'vitest';

const mocks = vi.hoisted(() => ({
  ensureLoaded: vi.fn(),
  ensureDetailAlbums: vi.fn(),
  currentSong: null as { id: number } | null
}));

vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: {
    detailAlbums: [],
    ensureLoaded: mocks.ensureLoaded,
    ensureDetailAlbums: mocks.ensureDetailAlbums
  }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    get currentSong() {
      return mocks.currentSong;
    }
  }
}));

import { songDetail } from '#lib/stores/song-detail.svelte.ts';

describe('songDetail', () => {
  beforeEach(() => {
    songDetail.close();
    mocks.currentSong = null;
    mocks.ensureLoaded.mockClear();
    mocks.ensureDetailAlbums.mockClear();
  });

  it('opens in default mode when no options are provided', () => {
    songDetail.open(42);

    expect(songDetail.isOpen).toBe(true);
    expect(songDetail.target).toMatchObject({
      songId: 42,
      albumKey: undefined,
      mode: undefined
    });
    expect(mocks.ensureLoaded).toHaveBeenCalledOnce();
    expect(mocks.ensureDetailAlbums).toHaveBeenCalledOnce();
  });

  it('opens in lyrics mode when requested and bumps seq on repeated opens', () => {
    songDetail.open(42);
    const firstSeq = songDetail.target?.seq ?? 0;

    songDetail.open(42, undefined, { mode: 'lyrics' });

    expect(songDetail.isOpen).toBe(true);
    expect(songDetail.target).toMatchObject({
      songId: 42,
      albumKey: undefined,
      mode: 'lyrics',
      seq: firstSeq + 1
    });
  });

  it('clears target and open state on close', () => {
    songDetail.open(42, undefined, { mode: 'lyrics' });
    songDetail.close();

    expect(songDetail.isOpen).toBe(false);
    expect(songDetail.target).toBeNull();
  });

  it('toggles open for the current playing song without a mode option and closes when open', () => {
    mocks.currentSong = { id: 99 };

    songDetail.toggle();
    expect(songDetail.isOpen).toBe(true);
    expect(songDetail.target).toMatchObject({
      songId: 99,
      mode: undefined
    });

    songDetail.toggle();
    expect(songDetail.isOpen).toBe(false);
    expect(songDetail.target).toBeNull();
  });
});

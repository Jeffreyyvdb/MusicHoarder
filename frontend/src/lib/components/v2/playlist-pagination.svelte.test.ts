import { describe, expect, it } from 'vitest';
import { createPlaylistPagination, PLAYLIST_PAGE_SIZE } from './playlist-pagination.svelte.ts';

describe('createPlaylistPagination', () => {
  it('starts at 150, increments by 150, and resets to 150 when playlist id changes', () => {
    let playlistId = $state(1);
    const pagination = createPlaylistPagination(() => playlistId);

    expect(PLAYLIST_PAGE_SIZE).toBe(150);
    expect(pagination.shown).toBe(150);

    pagination.loadMore();
    pagination.loadMore();
    expect(pagination.shown).toBe(450);

    // Switching to another playlist resets shown synchronously without a stale frame.
    playlistId = 2;
    expect(pagination.shown).toBe(150);

    // Loading more on the new playlist starts from 150, not 450.
    pagination.loadMore();
    expect(pagination.shown).toBe(300);

    // Switching back to the previous playlist also starts fresh at 150.
    playlistId = 1;
    expect(pagination.shown).toBe(150);
  });

  it('resets back to one page whenever search query, sort key, or sort direction changes', () => {
    const playlistId = 1;
    let query = $state('');
    let sortKey = $state('custom');
    let sortDir = $state('asc');

    const pagination = createPlaylistPagination(
      () => `${playlistId}\0${query}\0${sortKey}\0${sortDir}`
    );

    pagination.loadMore();
    expect(pagination.shown).toBe(300);

    query = 'midnight';
    expect(pagination.shown).toBe(150);

    pagination.loadMore();
    expect(pagination.shown).toBe(300);

    sortKey = 'title';
    expect(pagination.shown).toBe(150);

    pagination.loadMore();
    expect(pagination.shown).toBe(300);

    sortDir = 'desc';
    expect(pagination.shown).toBe(150);
  });
});

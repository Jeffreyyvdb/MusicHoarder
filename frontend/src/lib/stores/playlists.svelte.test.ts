import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { LibraryPlaylist } from '#lib/api-client.ts';

const api = vi.hoisted(() => ({
  addPlaylistSongs: vi.fn(),
  createPlaylist: vi.fn(),
  deletePlaylist: vi.fn(),
  fetchPlaylists: vi.fn(),
  importPlaylist: vi.fn(),
  removePlaylistSong: vi.fn(),
  reorderPlaylistSongs: vi.fn(),
  updatePlaylist: vi.fn()
}));
vi.mock('#lib/api/playlists.ts', () => api);

function makePlaylist(id: number, name: string): LibraryPlaylist {
  return {
    id,
    name,
    source: null,
    songIds: [],
    addedSongIds: [],
    missingCount: 0,
    exportToLibrary: false,
    exportedAtUtc: null,
    createdAtUtc: '2026-12-12T10:00:00Z',
    updatedAtUtc: '2026-12-12T10:00:00Z'
  };
}

async function loadStore(initial: LibraryPlaylist[]) {
  vi.resetModules();
  api.fetchPlaylists.mockResolvedValue({ playlists: initial, canExport: false });
  const { playlistsStore } = await import('./playlists.svelte.ts');
  await playlistsStore.load();
  return playlistsStore;
}

describe('playlists store sorting', () => {
  beforeEach(() => {
    for (const fn of Object.values(api)) fn.mockReset();
  });

  it('matches localeCompare ordering across mixed-case, accented, and tied names', async () => {
    const existing: LibraryPlaylist[] = [
      makePlaylist(12, 'Éclair'),
      makePlaylist(4, 'eclair'),
      makePlaylist(2, 'eclair'),
      makePlaylist(7, 'Björk'),
      makePlaylist(5, 'bjork'),
      makePlaylist(9, 'Café'),
      makePlaylist(3, 'cafe')
    ];
    const created = makePlaylist(1, 'Alpha');

    const expectedByLocaleCompare = [...existing, created].sort(
      (a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }) || a.id - b.id
    );

    const store = await loadStore(existing);
    api.createPlaylist.mockResolvedValue(created);

    await store.create(created.name);

    expect(store.playlists.map((p) => p.id)).toEqual(expectedByLocaleCompare.map((p) => p.id));
  });
});

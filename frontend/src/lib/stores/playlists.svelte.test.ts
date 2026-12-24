import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { LibraryPlaylist } from '#lib/api-client.ts';

const api = vi.hoisted(() => ({
  addPlaylistSongs: vi.fn(),
  createPlaylist: vi.fn(),
  deletePlaylist: vi.fn(),
  deletePlaylistCover: vi.fn(),
  fetchPlaylists: vi.fn(),
  importPlaylist: vi.fn(),
  removePlaylistSong: vi.fn(),
  reorderPlaylistSongs: vi.fn(),
  updatePlaylist: vi.fn(),
  uploadPlaylistCover: vi.fn()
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

  it('updates details, uploads a custom cover, and removes the cover', async () => {
    const initial = makePlaylist(10, 'Night Drive');
    const store = await loadStore([initial]);

    const updated = { ...initial, name: 'Late Night', description: 'Synthwave for highways' };
    api.updatePlaylist.mockResolvedValue(updated);
    const detailsResult = await store.updateDetails(10, {
      name: 'Late Night',
      description: 'Synthwave for highways'
    });
    expect(api.updatePlaylist).toHaveBeenCalledExactlyOnceWith(10, {
      name: 'Late Night',
      description: 'Synthwave for highways'
    });
    expect(detailsResult.description).toBe('Synthwave for highways');
    expect(store.byId.get(10)?.description).toBe('Synthwave for highways');

    const withCover = { ...updated, coverUrl: '/api/playlists/10/cover?v=12345' };
    const file = new File([new Uint8Array([0xff, 0xd8, 0xff])], 'cover.jpg', {
      type: 'image/jpeg'
    });
    api.uploadPlaylistCover.mockResolvedValue(withCover);
    const uploaded = await store.uploadCover(10, file);
    expect(api.uploadPlaylistCover).toHaveBeenCalledExactlyOnceWith(10, file);
    expect(uploaded.coverUrl).toBe('/api/playlists/10/cover?v=12345');
    expect(store.byId.get(10)?.coverUrl).toBe('/api/playlists/10/cover?v=12345');

    const cleared = { ...updated, coverUrl: null };
    api.deletePlaylistCover.mockResolvedValue(cleared);
    const removed = await store.removeCover(10);
    expect(api.deletePlaylistCover).toHaveBeenCalledExactlyOnceWith(10);
    expect(removed.coverUrl).toBeNull();
    expect(store.byId.get(10)?.coverUrl).toBeNull();
  });
});

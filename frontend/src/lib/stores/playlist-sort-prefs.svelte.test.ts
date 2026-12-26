import { beforeEach, describe, expect, it, vi } from 'vitest';
import { DEFAULT_PLAYLIST_SORT } from '#lib/playlist-sort-prefs.ts';
import { memoryStorage } from '#lib/testing/memory-storage.ts';

let storage: ReturnType<typeof memoryStorage>;

beforeEach(() => {
  vi.resetModules();
  storage = memoryStorage();
  vi.stubGlobal('window', { localStorage: storage });
});

const load = async () => (await import('./playlist-sort-prefs.svelte.ts')).playlistSortPrefs;

describe('playlistSortPrefs', () => {
  it('persists per-playlist sort preferences across reloads', async () => {
    const before = await load();
    before.init('user-1');
    before.set(42, { key: 'artist', dir: 'asc' });
    before.set(99, { key: 'dur', dir: 'desc' });

    vi.resetModules();
    const after = await load();
    after.init('user-1');
    expect(after.get(42)).toEqual({ key: 'artist', dir: 'asc' });
    expect(after.get(99)).toEqual({ key: 'dur', dir: 'desc' });
    expect(after.get(100)).toEqual(DEFAULT_PLAYLIST_SORT);
  });

  it('isolates sort preferences per account', async () => {
    const first = await load();
    first.init('user-1');
    first.set(42, { key: 'title', dir: 'desc' });

    vi.resetModules();
    const second = await load();
    second.init('user-2');
    expect(second.get(42)).toEqual(DEFAULT_PLAYLIST_SORT);
  });

  it('merges changes made in another tab before writing', async () => {
    const tab1 = await load();
    tab1.init('user-1');
    expect(tab1.get(1)).toEqual(DEFAULT_PLAYLIST_SORT);

    storage.setItem(
      'mh:playlist-sort:user-1',
      JSON.stringify([{ id: 5, key: 'album', dir: 'asc' }])
    );
    tab1.set(10, { key: 'added', dir: 'desc' });

    expect(JSON.parse(storage.items.get('mh:playlist-sort:user-1')!)).toEqual([
      { id: 5, key: 'album', dir: 'asc' },
      { id: 10, key: 'added', dir: 'desc' }
    ]);
    expect(tab1.get(5)).toEqual({ key: 'album', dir: 'asc' });
  });

  it('holds preferences in memory when storage throws', async () => {
    vi.stubGlobal('window', {
      localStorage: {
        getItem: () => null,
        setItem: () => {
          throw new Error('QuotaExceededError');
        }
      }
    });
    const prefs = await load();
    prefs.init('user-1');
    prefs.set(7, { key: 'dur', dir: 'asc' });
    expect(prefs.get(7)).toEqual({ key: 'dur', dir: 'asc' });
  });
});

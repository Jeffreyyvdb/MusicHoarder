import { describe, expect, it, vi } from 'vitest';
import { flushSync } from 'svelte';
import {
  CHIP_KEYS,
  CHIP_LABELS,
  CHIP_PREDICATES,
  createTrackListView,
  FRIEND_CHIP_KEYS,
  isTrackListSong,
  parseChips,
  serializeChips,
  SORT_KEYS,
  SORT_MENU_LABELS,
  tapActionFor,
  warmSearchCache,
  type ChipKey,
  type SortKey
} from './track-list-view.svelte';
import * as apiClient from './api-client';
import type { ApiSong } from './api-client';
import * as match from './search/match';

/**
 * The filter/sort state used to live inside TrackList.svelte, where none of this was reachable from
 * a test. Two behaviours are worth pinning:
 *
 *  • the coupling between the Spotify Liked chip and the sort key — it is the one filter that
 *    reorders the list, and turning it off has to restore the list's own default rather than strand
 *    the user on a sort key no column header can reach;
 *  • `countFor`, which is what makes plain AND safe to put in front of a user. Every chip advertises
 *    what pressing it would leave, so a combination with no overlap reads 0 *before* the click.
 */
function song(id: number, over: Partial<ApiSong> = {}): ApiSong {
  return {
    id,
    fileName: `track-${id}.flac`,
    title: `Track ${id}`,
    artist: 'Artist',
    album: 'Album',
    durationSeconds: 100,
    fileSizeBytes: 1000,
    ...over
  } as ApiSong;
}

const spotifySong = (id: number) => song(id, { spotifyLikedAtUtc: '2025-01-01T00:00:00Z' });
const localSong = (id: number) => song(id, { originKind: 'Scanned' });
const addedSong = (id: number) => song(id, { originKind: 'Downloaded', originSource: 'DirectUrl' });

/**
 * Chips are owned by the caller (in the app, by the URL), so the harness holds them and feeds them
 * back — exactly the loop LibraryV2 closes through `?f=`.
 */
function view(songs: ApiSong[], initialSortKey?: SortKey) {
  let chips = $state<ChipKey[]>([]);
  return createTrackListView({
    songs: () => songs,
    searchQuery: () => '',
    chips: () => chips,
    onChipsChange: (next) => {
      chips = next;
    },
    ...(initialSortKey ? { initialSortKey } : {})
  });
}

describe('chip serialisation', () => {
  it('round-trips through the ?f= param', () => {
    expect(parseChips(serializeChips(['lyrics', 'local']))).toEqual(['local', 'lyrics']);
  });

  // An old link, or a chip dropped in a later version, must narrow less rather than error out.
  it('drops unknown keys instead of failing', () => {
    expect(parseChips('local,not-a-chip,lyrics')).toEqual(['local', 'lyrics']);
    expect(parseChips(null)).toEqual([]);
    expect(parseChips('')).toEqual([]);
  });

  // Two URLs selecting the same chips must be the same string, or the back button sees false steps.
  it('normalises order and duplicates', () => {
    expect(parseChips('lyrics,local,lyrics')).toEqual(['local', 'lyrics']);
    expect(serializeChips(['lyrics', 'local'])).toBe(serializeChips(['local', 'lyrics']));
  });
});

describe('createTrackListView', () => {
  it('sorts by the Spotify save date while the Spotify Liked chip is on', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), spotifySong(2)]);
      expect(v.sortKey).toBe('added');

      v.toggleChip('spotify-liked');
      flushSync();
      expect(v.isChipActive('spotify-liked')).toBe(true);
      expect(v.sortKey).toBe('spotify');
      expect(v.sortDir).toBe('desc');
      expect(v.sorted.map((s) => s.id)).toEqual([2]);
    });
    cleanup();
  });

  it('restores the list default sort when the Spotify Liked chip is turned off', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), spotifySong(2)], 'liked');
      v.toggleChip('spotify-liked');
      flushSync();
      v.toggleChip('spotify-liked');
      flushSync();
      expect(v.isChipActive('spotify-liked')).toBe(false);
      expect(v.sortKey).toBe('liked');
    });
    cleanup();
  });

  // Pressing an unrelated chip must not disturb a sort the user chose.
  it('leaves the sort alone for chips other than Spotify Liked', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), localSong(2)]);
      v.toggleSort('title');
      flushSync();
      v.toggleChip('local');
      flushSync();
      expect(v.sortKey).toBe('title');
      expect(v.sortDir).toBe('asc');
    });
    cleanup();
  });

  it('requires every active chip to match', () => {
    const cleanup = $effect.root(() => {
      const both = song(3, { originKind: 'Scanned', likedAtUtc: '2026-01-01T00:00:00Z' });
      const v = view([localSong(1), song(2, { likedAtUtc: '2026-01-01T00:00:00Z' }), both]);

      v.toggleChip('local');
      flushSync();
      expect(v.sorted.map((s) => s.id).sort()).toEqual([1, 3]);

      v.toggleChip('mh-liked');
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([3]);
    });
    cleanup();
  });

  it('advertises what pressing a chip would leave, including a dead end', () => {
    const cleanup = $effect.root(() => {
      const v = view([localSong(1), localSong(2), addedSong(3)]);
      expect(v.countFor('local')).toBe(2);
      expect(v.countFor('added')).toBe(1);

      v.toggleChip('local');
      flushSync();
      // Scanned and downloaded are exclusive, so this pair can never overlap. The 0 has to be
      // visible before the click, which is the whole reason the count excludes the chip itself.
      expect(v.countFor('added')).toBe(0);
      // An active chip reports the current result count.
      expect(v.countFor('local')).toBe(2);
    });
    cleanup();
  });

  it('clears every chip and restores the sort in one call', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), spotifySong(2)], 'liked');
      v.toggleChip('lyrics');
      flushSync();
      v.toggleChip('spotify-liked');
      flushSync();
      expect(v.hasFilters).toBe(true);

      v.clearFilters();
      flushSync();
      expect(v.hasFilters).toBe(false);
      expect(v.chips).toEqual([]);
      expect(v.sortKey).toBe('liked');
    });
    cleanup();
  });

  it('toggles direction on a repeat sort click and defaults strings ascending', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), song(2)]);
      v.toggleSort('title');
      flushSync();
      expect(v.sortKey).toBe('title');
      expect(v.sortDir).toBe('asc');

      v.toggleSort('title');
      flushSync();
      expect(v.sortDir).toBe('desc');

      v.toggleSort('size');
      flushSync();
      expect(v.sortDir).toBe('desc');
    });
    cleanup();
  });

  it('reports stats over the filtered set, not the whole list', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), spotifySong(2)]);
      expect(v.stats.count).toBe(2);
      expect(v.stats.totalBytes).toBe(2000);

      v.toggleChip('spotify-liked');
      flushSync();
      expect(v.stats.count).toBe(1);
      expect(v.stats.totalSec).toBe(100);
    });
    cleanup();
  });
});

describe('the per-row search + sort caches', () => {
  /*
   * `songsStore` never mutates a row in place — a change always replaces it with a new object
   * (`patchSong`) inside a new array — so these caches, keyed by row identity, must treat an
   * unfamiliar object as a fresh row even when an old object with the same id is still "in" the
   * array a moment before. The tests below simulate exactly that: a `rows` array that is itself
   * `$state`, so reassigning it (rather than editing an element) is what a live refresh or a
   * heart tap actually does.
   */

  it('folds a row once and reuses it across a songs-array replacement, refolding only the row that changed', () => {
    const spy = vi.spyOn(match, 'normalizeFields');
    try {
      const cleanup = $effect.root(() => {
        const a = song(1, { title: 'Alpha' });
        const b = song(2, { title: 'Beta' });
        let rows = $state<ApiSong[]>([a, b]);
        let query = $state('al');
        const v = createTrackListView({ songs: () => rows, searchQuery: () => query });
        flushSync();
        expect(v.filtered.map((s) => s.id)).toEqual([1]);
        const callsAfterFirstFold = spy.mock.calls.length;
        expect(callsAfterFirstFold).toBe(2); // one call per row, not per field

        // A patchSong-style update: a NEW object for row 1, the same object for row 2.
        rows = [song(1, { title: 'Gamma' }), b];
        query = 'gam';
        flushSync();

        expect(v.filtered.map((s) => s.id)).toEqual([1]);
        // Only the replaced row needed folding again — row 2's cached fields were reused.
        expect(spy.mock.calls.length).toBe(callsAfterFirstFold + 1);
      });
      cleanup();
    } finally {
      spy.mockRestore();
    }
  });

  it('warms the search cache ahead of a query, so the first filter after it does no folding', async () => {
    const spy = vi.spyOn(match, 'normalizeFields');
    try {
      const rows = Array.from({ length: 10 }, (_, i) => song(i, { title: `Track ${i}` }));
      warmSearchCache(rows);
      // The warm runs on an idle/async callback (see `scheduleIdle`), not synchronously.
      expect(spy).not.toHaveBeenCalled();
      await new Promise((resolve) => setTimeout(resolve, 20));
      expect(spy.mock.calls.length).toBe(rows.length);

      const cleanup = $effect.root(() => {
        const v = createTrackListView({ songs: () => rows, searchQuery: () => 'track 3' });
        flushSync();
        expect(v.filtered.map((s) => s.id)).toEqual([3]);
      });
      cleanup();

      // Every row was already folded by the warm; filtering must not have folded any again.
      expect(spy.mock.calls.length).toBe(rows.length);
    } finally {
      spy.mockRestore();
    }
  });

  it("parses a row's date-based sort keys once, even across repeated re-sorts of the same rows", () => {
    const spy = vi.spyOn(apiClient, 'songAddedTime');
    try {
      const cleanup = $effect.root(() => {
        const v = view([
          song(1, { acquiredAtUtc: '2024-01-01T00:00:00Z' }),
          song(2, { acquiredAtUtc: '2025-01-01T00:00:00Z' })
        ]);
        flushSync();
        expect(v.sorted.map((s) => s.id)).toEqual([2, 1]);
        const callsAfterFirstSort = spy.mock.calls.length;
        expect(callsAfterFirstSort).toBe(2); // one per row

        v.setSortDir('asc');
        flushSync();
        expect(v.sorted.map((s) => s.id)).toEqual([1, 2]);
        // Flipping direction re-sorts the same two rows — neither needed its date parsed again.
        expect(spy.mock.calls.length).toBe(callsAfterFirstSort);
      });
      cleanup();
    } finally {
      spy.mockRestore();
    }
  });

  it("reflects a replaced row's new liked-date immediately rather than a stale cached one", () => {
    const cleanup = $effect.root(() => {
      const a = song(1, { likedAtUtc: '2024-01-01T00:00:00Z' });
      const b = song(2, { likedAtUtc: '2025-01-01T00:00:00Z' });
      let rows = $state<ApiSong[]>([a, b]);
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        initialSortKey: 'liked'
      });
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([2, 1]); // b was liked later

      // patchSong-style replace: a's like now postdates b's.
      rows = [song(1, { likedAtUtc: '2026-01-01T00:00:00Z' }), b];
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([1, 2]);
    });
    cleanup();
  });

  it('reacts to sidecar likedAtOf changes for mh-liked chip, countFor, and liked sort without replacing rows', () => {
    const cleanup = $effect.root(() => {
      const a = song(1, { likedAtUtc: '2024-01-01T00:00:00Z' });
      const b = song(2, { likedAtUtc: null });
      const rows = [a, b];
      let overrides = $state.raw<ReadonlyMap<number, string | null>>(new Map());
      const chips = $state<ChipKey[]>(['mh-liked']);
      const likedAtOf = (s: ApiSong) => {
        const o = overrides.get(s.id);
        return o !== undefined ? o : (s.likedAtUtc ?? null);
      };
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        chips: () => chips,
        initialSortKey: 'liked',
        likedAtOf
      });
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([1]);
      expect(v.countFor('mh-liked')).toBe(1);

      // Like song 2 in the sidecar: same row objects, but song 2 enters the filter and sorts first.
      overrides = new Map([[2, '2026-01-01T00:00:00Z']]);
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([1, 2]);
      expect(v.sorted.map((s) => s.id)).toEqual([2, 1]);
      expect(v.countFor('mh-liked')).toBe(2);

      // Unlike song 1 in the sidecar: drops out immediately.
      overrides = new Map([
        [1, null],
        [2, '2026-01-01T00:00:00Z']
      ]);
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([2]);
      expect(v.countFor('mh-liked')).toBe(1);
    });
    cleanup();
  });
});

describe('the sort menu', () => {
  // A phone has no column headers, so the menu is the only way to every sort — including the two
  // no header can reach: Date liked, and Date added once another sort has been chosen.
  it('offers every sort key exactly once, each with a sentence-case label', () => {
    const all: SortKey[] = [
      'added',
      'liked',
      'spotify',
      'title',
      'artist',
      'album',
      'year',
      'size',
      'match',
      'dur'
    ];
    expect([...SORT_KEYS].sort()).toEqual([...all].sort());
    expect(new Set(SORT_KEYS).size).toBe(SORT_KEYS.length);
    for (const k of SORT_KEYS) expect(SORT_MENU_LABELS[k]).toMatch(/^[A-Z][a-z ]+$/);
  });

  it('keeps the direction when the checked key is picked again, and resets it for a new key', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), song(2)]);
      v.setSortDir('asc');
      flushSync();
      v.setSortKey('added');
      flushSync();
      expect(v.sortKey).toBe('added');
      expect(v.sortDir).toBe('asc');

      v.setSortKey('artist');
      flushSync();
      expect(v.sortDir).toBe('asc');
      v.setSortKey('liked');
      flushSync();
      expect(v.sortKey).toBe('liked');
      expect(v.sortDir).toBe('desc');
    });
    cleanup();
  });

  // Once another sort is chosen, the default must still be reachable: the old header-only UI lost it.
  it('can return to Date added after another sort was chosen', () => {
    const cleanup = $effect.root(() => {
      const v = view([song(1), song(2)]);
      v.toggleSort('title');
      flushSync();
      v.setSortKey('added');
      flushSync();
      expect(v.sortKey).toBe('added');
      expect(v.sortDir).toBe('desc');
    });
    cleanup();
  });
});

describe('chip vocabulary', () => {
  it('labels every chip, without the app name', () => {
    for (const k of CHIP_KEYS) {
      expect(CHIP_LABELS[k]).toBeTruthy();
      expect(CHIP_LABELS[k]).not.toMatch(/MusicHoarder/);
    }
    expect(CHIP_LABELS['mh-liked']).toBe('Favourites');
    expect(CHIP_LABELS['spotify-liked']).toBe('Spotify liked');
  });

  it('gives accounts that are not the admin only the chips their dataset can answer', () => {
    expect(FRIEND_CHIP_KEYS).toEqual(['mh-liked', 'video', 'lyrics']);
    for (const k of FRIEND_CHIP_KEYS) expect(CHIP_KEYS).toContain(k);
  });
});

describe('isTrackListSong', () => {
  const built = { isBuilt: true };
  const downloaded = { ...built, originKind: 'Downloaded' as const };
  const liked = { likedAtUtc: '2026-01-01T00:00:00Z' };

  it('covers your own source files, and those still waiting on review before they are built', () => {
    expect(isTrackListSong(song(1, { ...built, originKind: 'Scanned' }))).toBe(true);
    expect(
      isTrackListSong(song(1, { isBuilt: false, originKind: 'Scanned', enrichmentStatus: 2 }))
    ).toBe(true);
    expect(
      isTrackListSong(song(1, { isBuilt: false, originKind: 'Scanned', enrichmentStatus: 3 }))
    ).toBe(false);
    expect(
      isTrackListSong(song(1, { isBuilt: false, originKind: 'Downloaded', enrichmentStatus: 2 }))
    ).toBe(false);
  });

  it('covers downloads you liked on Spotify, hearted here, or added from a link', () => {
    expect(
      isTrackListSong(song(1, { ...downloaded, spotifyLikedAtUtc: '2026-01-01T00:00:00Z' }))
    ).toBe(true);
    expect(isTrackListSong(song(1, { ...downloaded, ...liked }))).toBe(true);
    expect(isTrackListSong(song(1, { ...downloaded, originSource: 'DirectUrl' }))).toBe(true);
  });

  it('leaves out what the pipeline fetched on its own until you heart it', () => {
    for (const originSource of [
      'SpotifyPlaylist',
      'DeezerPlaylist',
      'YouTubePlaylist',
      'ArtistRequest',
      'FollowedArtist',
      'AlbumCompletion'
    ] as const) {
      expect(isTrackListSong(song(1, { ...downloaded, originSource }))).toBe(false);
      expect(isTrackListSong(song(1, { ...downloaded, originSource, ...liked }))).toBe(true);
    }
    expect(isTrackListSong(song(1, { ...built, originKind: 'Synced' }))).toBe(false);
    expect(isTrackListSong(song(1, { ...built, originKind: 'Synced', ...liked }))).toBe(true);
  });

  it('counts a Spotify like on an album fill', () => {
    expect(
      isTrackListSong(
        song(1, {
          ...downloaded,
          originSource: 'AlbumCompletion',
          isAlbumFill: true,
          spotifyLikedAtUtc: '2026-01-01T00:00:00Z'
        })
      )
    ).toBe(true);
  });

  // A quality upgrade moves a local file into the download root, and a link add can lose its
  // wishlist row. Either way nothing says a collection fetched it, so it stays yours.
  it('keeps a download that no collection fetched', () => {
    expect(isTrackListSong(song(1, downloaded))).toBe(true);
    expect(isTrackListSong(song(1, { ...downloaded, originSource: 'None' }))).toBe(true);
    expect(isTrackListSong(song(1, built))).toBe(true);
  });

  // The stored intent outlives the wishlist link the origin is derived from.
  it('leaves out an album fill whose wishlist link is gone', () => {
    expect(isTrackListSong(song(1, { ...downloaded, isAlbumFill: true }))).toBe(false);
    expect(isTrackListSong(song(1, { ...downloaded, acquisitionIntent: 'AlbumFill' }))).toBe(false);
  });

  // Playing is not choosing: shuffling a playlist through once must not adopt every track on it.
  it('is not changed by plays', () => {
    expect(
      isTrackListSong(song(1, { ...downloaded, originSource: 'SpotifyPlaylist', playCount: 12 }))
    ).toBe(false);
  });

  it('needs a download to be built, even a liked one', () => {
    const unbuilt = { ...downloaded, isBuilt: false };
    expect(isTrackListSong(song(1, { ...unbuilt, ...liked }))).toBe(false);
    expect(
      isTrackListSong(song(1, { ...unbuilt, spotifyLikedAtUtc: '2026-01-01T00:00:00Z' }))
    ).toBe(false);
    expect(isTrackListSong(song(1, { ...unbuilt, originSource: 'DirectUrl' }))).toBe(false);
  });

  it('keeps every built song of a library shared with you', () => {
    expect(isTrackListSong(song(1, { ...built, sharedByUserId: 'grantor' }))).toBe(true);
    expect(isTrackListSong(song(1, { isBuilt: false, sharedByUserId: 'grantor' }))).toBe(false);
  });
});

describe('tapActionFor', () => {
  // A tap on the song you are listening to must never pause or restart it.
  it('opens Now Playing for the loaded row and plays any other', () => {
    expect(tapActionFor(4, 4)).toBe('open');
    expect(tapActionFor(4, 5)).toBe('play');
    expect(tapActionFor(4, null)).toBe('play');
    expect(tapActionFor(4, undefined)).toBe('play');
  });
});

describe('countFor single-pass derivation and edge cases', () => {
  const richSongs = (): ApiSong[] => [
    song(1, {
      title: 'Alpha Echo',
      originKind: 'Scanned',
      likedAtUtc: '2026-01-01T00:00:00Z',
      hasSyncedLyrics: true,
      hasMusicVideo: true,
      releaseClassification: 'Unreleased'
    }),
    song(2, {
      title: 'Alpha Bravo',
      originKind: 'Scanned',
      hasPlainLyrics: true
    }),
    song(3, {
      title: 'Charlie Delta',
      originKind: 'Downloaded',
      originSource: 'DirectUrl',
      spotifyLikedAtUtc: '2025-06-01T00:00:00Z',
      likedAtUtc: '2026-02-01T00:00:00Z',
      hasMusicVideo: true
    }),
    song(4, {
      title: 'Alpha Zulu',
      originKind: 'Downloaded',
      originSource: 'DirectUrl',
      spotifyLikedAtUtc: '2025-07-01T00:00:00Z',
      hasSyncedLyrics: true
    })
  ];

  it('matches multi-chip AND semantics across 0, 1, multiple chips, search queries, and dead ends', () => {
    const rows = richSongs();
    let chips = $state<ChipKey[]>([]);
    let query = $state('');
    const v = createTrackListView({
      songs: () => rows,
      searchQuery: () => query,
      chips: () => chips,
      onChipsChange: (next) => {
        chips = next;
      }
    });

    // 0 active chips
    expect(v.countFor('spotify-liked')).toBe(2);
    expect(v.countFor('mh-liked')).toBe(2);
    expect(v.countFor('local')).toBe(2);
    expect(v.countFor('added')).toBe(2);
    expect(v.countFor('video')).toBe(2);
    expect(v.countFor('lyrics')).toBe(3);
    expect(v.countFor('unreleased')).toBe(1);

    // 1 active chip: 'local' leaves rows [1, 2]
    chips = ['local'];
    expect(v.filtered.map((s) => s.id)).toEqual([1, 2]);
    expect(v.countFor('local')).toBe(2);
    expect(v.countFor('mh-liked')).toBe(1);
    expect(v.countFor('lyrics')).toBe(2);
    expect(v.countFor('video')).toBe(1);
    expect(v.countFor('unreleased')).toBe(1);
    // Dead-end combination: local + added or local + spotify-liked have zero overlap
    expect(v.countFor('added')).toBe(0);
    expect(v.countFor('spotify-liked')).toBe(0);

    // Multiple active chips: 'local' + 'mh-liked' leaves row [1]
    chips = ['local', 'mh-liked'];
    expect(v.filtered.map((s) => s.id)).toEqual([1]);
    expect(v.countFor('local')).toBe(1);
    expect(v.countFor('mh-liked')).toBe(1);
    expect(v.countFor('lyrics')).toBe(1);
    expect(v.countFor('video')).toBe(1);
    expect(v.countFor('unreleased')).toBe(1);
    expect(v.countFor('added')).toBe(0);

    // Search query narrows the base for every chip count ('alpha' matches rows [1, 2, 4])
    chips = [];
    query = 'alpha';
    expect(v.filtered.map((s) => s.id)).toEqual([1, 2, 4]);
    expect(v.countFor('local')).toBe(2);
    expect(v.countFor('added')).toBe(1);
    expect(v.countFor('spotify-liked')).toBe(1);
    expect(v.countFor('mh-liked')).toBe(1);
    expect(v.countFor('lyrics')).toBe(3);
    expect(v.countFor('video')).toBe(1);

    // Search query + active chip: 'alpha' + 'added' leaves row [4]
    chips = ['added'];
    expect(v.filtered.map((s) => s.id)).toEqual([4]);
    expect(v.countFor('added')).toBe(1);
    expect(v.countFor('spotify-liked')).toBe(1);
    expect(v.countFor('lyrics')).toBe(1);
    expect(v.countFor('local')).toBe(0);
    expect(v.countFor('mh-liked')).toBe(0);
  });

  it('handles empty song lists and duplicate keys in chips', () => {
    const emptyView = createTrackListView({
      songs: () => [],
      searchQuery: () => '',
      chips: () => ['local', 'lyrics']
    });
    for (const key of CHIP_KEYS) {
      expect(emptyView.countFor(key)).toBe(0);
    }

    const rows = richSongs();
    const dupView = createTrackListView({
      songs: () => rows,
      searchQuery: () => '',
      chips: () => ['local', 'local']
    });
    expect(dupView.filtered.map((s) => s.id)).toEqual([1, 2]);
    expect(dupView.countFor('local')).toBe(2);
    expect(dupView.countFor('mh-liked')).toBe(1);
    expect(dupView.countFor('added')).toBe(0);
  });

  it('invokes each inactive chip predicate at most once per row in filtered across all countFor reads', () => {
    const rows = richSongs();
    const spies = Object.fromEntries(
      CHIP_KEYS.map((key) => [key, vi.spyOn(CHIP_PREDICATES, key)])
    ) as Record<ChipKey, ReturnType<typeof vi.spyOn>>;

    try {
      let chips = $state<ChipKey[]>(['local']);
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        chips: () => chips
      });

      const filteredRows = v.filtered;
      expect(filteredRows.map((s) => s.id)).toEqual([1, 2]);

      for (const key of CHIP_KEYS) spies[key].mockClear();

      // Read every chip count twice (mirroring desktop chipRow + mobile tracksMenu).
      for (let pass = 0; pass < 2; pass++) {
        for (const key of CHIP_KEYS) {
          void v.countFor(key);
        }
      }

      for (const key of CHIP_KEYS) {
        if (key === 'local') continue;
        expect(spies[key]).toHaveBeenCalledTimes(filteredRows.length);
      }

      // Dead-end combination: filtered is empty, so inactive predicates are not called at all.
      chips = ['local', 'added'];
      expect(v.filtered).toEqual([]);
      for (const key of CHIP_KEYS) spies[key].mockClear();

      for (const key of CHIP_KEYS) {
        expect(v.countFor(key)).toBe(0);
      }
      for (const key of CHIP_KEYS) {
        if (key === 'local' || key === 'added') continue;
        expect(spies[key]).not.toHaveBeenCalled();
      }
    } finally {
      for (const key of CHIP_KEYS) spies[key].mockRestore();
    }
  });
});

describe('text and null-last sorting', () => {
  it('sorts title, artist, and album in ascending and descending order with cached collator', () => {
    const rows = [
      song(1, { title: 'zebra', artist: 'The Cure', album: 'Wish' }),
      song(2, { title: 'Apple', artist: 'björk', album: 'Debut' }),
      song(3, { title: 'banana', artist: 'Aphex Twin', album: 'Selected Ambient Works' }),
      song(4, { title: 'Apple', artist: 'Aphex Twin', album: 'Debut' })
    ];
    const v = createTrackListView({
      songs: () => rows,
      searchQuery: () => ''
    });

    // Title ascending (default for string keys) — preserves relative order on equal keys (2 before 4)
    v.toggleSort('title');
    expect(v.sortDir).toBe('asc');
    expect(v.sorted.map((s) => s.id)).toEqual([2, 4, 3, 1]);

    // Title descending
    v.toggleSort('title');
    expect(v.sortDir).toBe('desc');
    expect(v.sorted.map((s) => s.id)).toEqual([1, 3, 2, 4]);

    // Artist ascending / descending
    v.toggleSort('artist');
    expect(v.sortDir).toBe('asc');
    expect(v.sorted.map((s) => s.id)).toEqual([3, 4, 2, 1]);

    v.toggleSort('artist');
    expect(v.sortDir).toBe('desc');
    expect(v.sorted.map((s) => s.id)).toEqual([1, 2, 3, 4]);

    // Album ascending / descending
    v.toggleSort('album');
    expect(v.sortDir).toBe('asc');
    expect(v.sorted.map((s) => s.id)).toEqual([2, 4, 3, 1]);

    v.toggleSort('album');
    expect(v.sortDir).toBe('desc');
    expect(v.sorted.map((s) => s.id)).toEqual([1, 3, 2, 4]);
  });

  it('keeps null matchConfidence rows last in both ascending and descending match sorts', () => {
    const rows = [
      song(1, { matchConfidence: null }),
      song(2, { matchConfidence: 0.4 }),
      song(3, { matchConfidence: 0.9 }),
      song(4, { matchConfidence: undefined })
    ];
    const v = createTrackListView({
      songs: () => rows,
      searchQuery: () => ''
    });

    v.toggleSort('match');
    expect(v.sortDir).toBe('desc');
    expect(v.sorted.map((s) => s.id)).toEqual([3, 2, 1, 4]);

    v.toggleSort('match');
    expect(v.sortDir).toBe('asc');
    expect(v.sorted.map((s) => s.id)).toEqual([2, 3, 1, 4]);
  });

  it('filters and counts tracks using the live isDownloaded predicate for the downloaded chip', () => {
    expect(parseChips('downloaded')).toEqual(['downloaded']);
    const downloadedIds = new Set([2, 3]);
    let activeChips: ChipKey[] = [];
    const rows = [song(1), song(2), song(3)];
    const v = createTrackListView({
      songs: () => rows,
      searchQuery: () => '',
      chips: () => activeChips,
      onChipsChange: (next) => {
        activeChips = next;
      },
      isDownloaded: (s) => downloadedIds.has(s.id)
    });

    expect(v.countFor('downloaded')).toBe(2);
    activeChips = ['downloaded'];
    expect(v.filtered.map((s) => s.id)).toEqual([2, 3]);
    expect(v.countFor('downloaded')).toBe(2);

    downloadedIds.delete(2);
    expect(v.filtered.map((s) => s.id)).toEqual([3]);
    expect(v.countFor('downloaded')).toBe(1);
  });

  it('recomputes only the downloaded chip count when isDownloaded changes without re-evaluating the seven other chip predicates', () => {
    const rows = [
      spotifySong(1),
      localSong(2),
      addedSong(3),
      song(4, { hasSyncedLyrics: true, hasMusicVideo: true })
    ];
    const downloadedIds = new Set<number>([1]);
    const otherKeys = CHIP_KEYS.filter((key) => key !== 'downloaded');
    const spies = Object.fromEntries(
      otherKeys.map((key) => [key, vi.spyOn(CHIP_PREDICATES, key)])
    ) as Record<Exclude<ChipKey, 'downloaded'>, ReturnType<typeof vi.spyOn>>;

    try {
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        chips: () => [],
        isDownloaded: (s) => downloadedIds.has(s.id)
      });

      // Initial pass computes all 8 chips.
      expect(v.countFor('downloaded')).toBe(1);
      expect(v.countFor('spotify-liked')).toBe(1);
      expect(v.countFor('local')).toBe(1);
      expect(v.countFor('added')).toBe(1);
      expect(v.countFor('lyrics')).toBe(1);
      expect(v.countFor('video')).toBe(1);
      for (const key of otherKeys) {
        expect(spies[key]).toHaveBeenCalledTimes(rows.length);
        spies[key].mockClear();
      }

      // Mutating the isDownloaded source updates downloaded count with zero re-evaluations of the 7 other predicates.
      downloadedIds.add(2);
      downloadedIds.add(4);
      expect(v.countFor('downloaded')).toBe(3);
      for (const key of otherKeys) {
        void v.countFor(key);
        expect(spies[key]).not.toHaveBeenCalled();
      }
    } finally {
      for (const key of otherKeys) spies[key].mockRestore();
    }
  });
});

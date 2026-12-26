import { describe, expect, it, vi } from 'vitest';
import { flushSync } from 'svelte';
import { SvelteSet } from 'svelte/reactivity';
import {
  CHIP_KEYS,
  CHIP_PREDICATES,
  FRIEND_CHIP_KEYS,
  createTrackListView,
  isTrackListSong,
  parseChips,
  serializeChips,
  tapActionFor,
  warmSearchCache,
  type ChipKey,
  type SortKey
} from './track-list-view.svelte';
import type { ApiSong } from './api-client';
import * as songsApi from './api/songs';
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
        const a = song(1, { title: 'Alpha', album: 'One' });
        const b = song(2, { title: 'Beta', album: 'Two' });
        let rows = $state.raw<ApiSong[]>([a, b]);
        let query = $state('al');
        const v = createTrackListView({ songs: () => rows, searchQuery: () => query });
        flushSync();
        expect(v.filtered.map((s) => s.id)).toEqual([1]);
        const callsAfterFirstFold = spy.mock.calls.length;
        expect(callsAfterFirstFold).toBe(2); // one call per row, not per field

        // A patchSong-style update: a NEW object for row 1, the same object for row 2.
        rows = [song(1, { title: 'Gamma', album: 'One' }), b];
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
    vi.useFakeTimers();
    const spy = vi.spyOn(match, 'normalizeFields');
    try {
      const rows = Array.from({ length: 10 }, (_, i) => song(i, { title: `Track ${i}` }));
      warmSearchCache(rows);
      // The warm runs on an idle/async callback (see `scheduleIdle`), not synchronously.
      expect(spy).not.toHaveBeenCalled();
      vi.runAllTimers();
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
      vi.useRealTimers();
    }
  });

  it("parses a row's date-based sort keys once, even across repeated re-sorts of the same rows", () => {
    const spy = vi.spyOn(songsApi, 'songAddedTime');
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

  // A quality upgrade moves a local file into the download root, and a link add can lose its
  // wishlist row. Either way nothing says a collection fetched it, so it stays yours.
  it('keeps a download that no collection fetched', () => {
    expect(isTrackListSong(song(1, downloaded))).toBe(true);
    expect(isTrackListSong(song(1, { ...downloaded, originSource: 'None' }))).toBe(true);
    expect(isTrackListSong(song(1, built))).toBe(true);
  });

  it('needs a download to be built, even a liked one', () => {
    const unbuilt = { ...downloaded, isBuilt: false };
    expect(isTrackListSong(song(1, { ...unbuilt, ...liked }))).toBe(false);
    expect(
      isTrackListSong(song(1, { ...unbuilt, spotifyLikedAtUtc: '2026-01-01T00:00:00Z' }))
    ).toBe(false);
    expect(isTrackListSong(song(1, { ...unbuilt, originSource: 'DirectUrl' }))).toBe(false);
  });

  it('covers a song shared with you only once you heart it', () => {
    const shared = { ...built, sharedByUserId: 'grantor' };
    expect(isTrackListSong(song(1, shared))).toBe(false);
    expect(isTrackListSong(song(1, { ...shared, ...liked }))).toBe(true);
    expect(isTrackListSong(song(1, shared), () => liked.likedAtUtc)).toBe(true);
    expect(isTrackListSong(song(1, { ...shared, ...liked, isBuilt: false }))).toBe(false);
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
    const downloadedIds = new SvelteSet([2, 3]);
    let activeChips = $state<ChipKey[]>([]);
    const rows = [song(1), song(2), song(3)];
    const cleanup = $effect.root(() => {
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
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([2, 3]);
      expect(v.countFor('downloaded')).toBe(2);

      downloadedIds.delete(2);
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([3]);
      expect(v.countFor('downloaded')).toBe(1);
    });
    cleanup();
  });

  it('recomputes only the downloaded chip count when isDownloaded changes without re-evaluating the other chip predicates', () => {
    const rows = [
      spotifySong(1),
      localSong(2),
      addedSong(3),
      song(4, { hasSyncedLyrics: true, hasMusicVideo: true })
    ];
    const downloadedIds = new SvelteSet<number>([1]);
    const otherKeys = CHIP_KEYS.filter((key) => key !== 'downloaded');
    const spies = Object.fromEntries(
      otherKeys.map((key) => [key, vi.spyOn(CHIP_PREDICATES, key)])
    ) as Record<Exclude<ChipKey, 'downloaded'>, ReturnType<typeof vi.spyOn>>;

    const cleanup = $effect.root(() => {
      try {
        const v = createTrackListView({
          songs: () => rows,
          searchQuery: () => '',
          chips: () => [],
          isDownloaded: (s) => downloadedIds.has(s.id)
        });

        // Initial pass computes every chip.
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

        // Mutating the isDownloaded source updates downloaded count with zero re-evaluations of the other chip predicates.
        downloadedIds.add(2);
        downloadedIds.add(4);
        flushSync();
        expect(v.countFor('downloaded')).toBe(3);
        for (const key of otherKeys) {
          void v.countFor(key);
          expect(spies[key]).not.toHaveBeenCalled();
        }
      } finally {
        for (const key of otherKeys) spies[key].mockRestore();
      }
    });
    cleanup();
  });

  it('sorts by playCount and bitrate descending by default with deterministic tie-breaking and live playCountOf', () => {
    const cleanup = $effect.root(() => {
      const rows = [
        song(1, { title: 'Beta', playCount: 5, bitRate: 320 }),
        song(2, { title: 'Alpha', playCount: 5, bitRate: 1411 }),
        song(3, { title: 'Gamma', playCount: 12, bitRate: null })
      ];
      let liveCounts = $state.raw<ReadonlyMap<number, number>>(new Map());
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        playCountOf: (s) => liveCounts.get(s.id) ?? s.playCount ?? 0
      });

      v.toggleSort('playCount');
      flushSync();
      expect(v.sortKey).toBe('playCount');
      expect(v.sortDir).toBe('desc');
      // 3 has 12 plays; 2 and 1 tie at 5 plays -> Alpha before Beta
      expect(v.sorted.map((s) => s.id)).toEqual([3, 2, 1]);

      // Live playCountOf override promotes song 1 above all others
      liveCounts = new Map([[1, 20]]);
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([1, 3, 2]);

      v.toggleSort('playCount');
      flushSync();
      expect(v.sortDir).toBe('asc');
      expect(v.sorted.map((s) => s.id)).toEqual([2, 3, 1]);

      v.toggleSort('bitrate');
      flushSync();
      expect(v.sortKey).toBe('bitrate');
      expect(v.sortDir).toBe('desc');
      expect(v.sorted.map((s) => s.id)).toEqual([2, 1, 3]);
    });
    cleanup();
  });

  it('supports the lossless chip for both admin and friend views', () => {
    expect(CHIP_KEYS).toContain('lossless');
    expect(FRIEND_CHIP_KEYS).toContain('lossless');
    expect(parseChips('lossless')).toEqual(['lossless']);

    const cleanup = $effect.root(() => {
      const rows = [
        song(1, { extension: '.flac', fileName: 'a.flac' }),
        song(2, { extension: '.mp3', fileName: 'b.mp3' }),
        song(3, { extension: '.wav', fileName: 'c.wav' }),
        song(4, { extension: '.alac', fileName: 'd.alac' })
      ];
      const v = view(rows);
      expect(v.countFor('lossless')).toBe(3);

      v.toggleChip('lossless');
      flushSync();
      expect(v.filtered.map((s) => s.id)).toEqual([1, 3, 4]);
    });
    cleanup();
  });

  it('preserves exact sort order across search queries and chip toggles without re-sorting filtered rows', () => {
    const cleanup = $effect.root(() => {
      const rows = [
        song(1, { title: 'Charlie', artist: 'B', extension: '.flac', originKind: 'Scanned' }),
        song(2, { title: 'Alpha', artist: 'A', extension: '.mp3', originKind: 'Scanned' }),
        song(3, { title: 'Bravo', artist: 'A', extension: '.flac', originKind: 'Downloaded' }),
        song(4, { title: 'Alpha', artist: 'C', extension: '.flac', originKind: 'Scanned' })
      ];
      let query = $state('');
      let chips = $state<ChipKey[]>([]);
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => query,
        chips: () => chips,
        onChipsChange: (next) => {
          chips = next;
        },
        initialSortKey: 'title'
      });

      // Default desc by title -> Charlie (1), Bravo (3), Alpha (2), Alpha (4) (stable tie order)
      expect(v.sorted.map((s) => s.id)).toEqual([1, 3, 2, 4]);

      // Toggle to asc -> Alpha (2), Alpha (4), Bravo (3), Charlie (1)
      v.toggleSort('title');
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([2, 4, 3, 1]);

      // Apply lossless chip -> keeps exact sorted subsequence [4, 3, 1]
      v.toggleChip('lossless');
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([4, 3, 1]);

      // Narrow with search query -> keeps exact sorted subsequence [4]
      query = 'alpha';
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([4]);

      // Clear chip and search -> returns full sorted order [2, 4, 3, 1]
      v.toggleChip('lossless');
      query = '';
      flushSync();
      expect(v.sorted.map((s) => s.id)).toEqual([2, 4, 3, 1]);
    });
    cleanup();
  });

  it('sorts by rating descending by default with unrated tracks last and live ratingOf updates', () => {
    const cleanup = $effect.root(() => {
      const rows = [
        song(1, { title: 'Beta', rating: 4 }),
        song(2, { title: 'Alpha', rating: 4 }),
        song(3, { title: 'Unrated', rating: null }),
        song(4, { title: 'Top', rating: 5 }),
        song(5, { title: 'Low', rating: 2 })
      ];
      let liveRatings = $state.raw<ReadonlyMap<number, number | null>>(new Map());
      const v = createTrackListView({
        songs: () => rows,
        searchQuery: () => '',
        ratingOf: (s) => (liveRatings.has(s.id) ? liveRatings.get(s.id) : s.rating)
      });

      v.toggleSort('rating');
      flushSync();
      expect(v.sortKey).toBe('rating');
      expect(v.sortDir).toBe('desc');
      // 5 -> 4 (Alpha then Beta) -> 2 -> unrated last
      expect(v.sorted.map((s) => s.id)).toEqual([4, 2, 1, 5, 3]);

      // Ascending still keeps unrated tracks last
      v.toggleSort('rating');
      flushSync();
      expect(v.sortDir).toBe('asc');
      expect(v.sorted.map((s) => s.id)).toEqual([5, 2, 1, 4, 3]);

      // Live ratingOf override reorders immediately
      v.toggleSort('rating');
      liveRatings = new Map([[3, 5]]);
      flushSync();
      expect(v.sortDir).toBe('desc');
      // Both Top (4) and Unrated (3) are now 5 stars -> Top before Unrated alphabetically
      expect(v.sorted.map((s) => s.id)).toEqual([4, 3, 2, 1, 5]);
    });
    cleanup();
  });
});

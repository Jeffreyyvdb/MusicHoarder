import { untrack } from 'svelte';
import {
  albumKeyForSong,
  hasMusicVideo,
  isAddedByLink,
  isLocalFile,
  isLosslessSong,
  isSpotifyLiked,
  mapEnrichmentStatus,
  songAddedTime,
  songLikedTime,
  spotifyAddedTime,
  type ApiSong,
  type SongOriginSource
} from '#lib/api/songs.ts';
import { isBuiltSong } from '#lib/album-sections.ts';
import {
  filterBySearch,
  normalizeFields,
  searchTerms,
  type SearchEntry
} from '#lib/search/match.ts';
import { isAnyUnreleasedSong } from '#lib/release-status.ts';

export type SortKey =
  | 'added'
  | 'liked'
  | 'spotify'
  | 'playCount'
  | 'bitrate'
  | 'title'
  | 'artist'
  | 'album'
  | 'year'
  | 'size'
  | 'match'
  | 'dur';

const STRING_KEYS: SortKey[] = ['title', 'artist', 'album'];
const textCollator = new Intl.Collator();

/**
 * Every sort the list offers, in the order the "Sort and filter" menu lists them: the two date
 * sorts first (what a library is usually browsed by), then the metadata columns. Every key is
 * reachable here — including Date added once another sort is chosen, and Date liked, which no
 * column header has — so a phone, which shows no column headers, loses nothing.
 */
export const SORT_KEYS: readonly SortKey[] = [
  'added',
  'liked',
  'spotify',
  'playCount',
  'bitrate',
  'title',
  'artist',
  'album',
  'year',
  'size',
  'match',
  'dur'
];

/** Menu labels (sentence case, shared with the Android Sort menu). */
export const SORT_MENU_LABELS: Record<SortKey, string> = {
  added: 'Date added',
  liked: 'Date liked',
  spotify: 'Spotify save date',
  playCount: 'Play count',
  bitrate: 'Bitrate',
  title: 'Title',
  artist: 'Artist',
  album: 'Album',
  year: 'Year',
  size: 'Size',
  match: 'Match',
  dur: 'Duration'
};

/** The direction a sort key starts in: A–Z for words, newest/largest first for everything else. */
export function defaultSortDir(k: SortKey): 'asc' | 'desc' {
  return STRING_KEYS.includes(k) ? 'asc' : 'desc';
}

/** The lower-case form, for the running summary ("by added ↓"). */
export const SORT_LABELS: Record<SortKey, string> = {
  added: 'added',
  liked: 'liked',
  spotify: 'Spotify save date',
  playCount: 'play count',
  bitrate: 'bitrate',
  title: 'title',
  artist: 'artist',
  album: 'album',
  year: 'year',
  size: 'size',
  match: 'match',
  dur: 'duration'
};

const UNKNOWN_ARTIST = 'Unknown Artist';

/** Album-artist-preferred, matching buildArtistGroups / the `?artist=` browse filter. */
export function artistOf(s: ApiSong): string {
  return (s.albumArtist ?? s.artist ?? '').trim() || UNKNOWN_ARTIST;
}
export function titleOf(s: ApiSong): string {
  return (s.title ?? s.fileName).trim() || s.fileName;
}
export function hasLyrics(s: ApiSong): boolean {
  return Boolean(s.hasSyncedLyrics || s.hasPlainLyrics || s.lrclibId);
}
/** Stored match confidence, or null when the pipeline never recorded one — never invented. */
export function matchValue(s: ApiSong): number | null {
  if (typeof s.matchConfidence !== 'number') return null;
  return Math.max(0, Math.min(1, s.matchConfidence));
}

/**
 * Whether the pipeline fetched a track for one of its own collections rather than because you asked
 * for that track. A table, so a new origin cannot reach My tracks without a decision here.
 *
 * `None` is a download with no wishlist link left. That is mostly a local file a quality upgrade
 * moved into the download root, or a link add whose wishlist row was deleted, so it stays yours.
 */
const FETCHED_FOR_A_COLLECTION: Record<SongOriginSource, boolean> = {
  None: false,
  SpotifyLiked: false,
  DirectUrl: false,
  SpotifyPlaylist: true,
  DeezerPlaylist: true,
  YouTubePlaylist: true,
  AlbumCompletion: true,
  ArtistRequest: true,
  FollowedArtist: true
};

/**
 * What My tracks covers: the music you chose yourself. That is your own source files, tracks you
 * liked on Spotify, tracks you hearted here, and tracks you added from a link. What the pipeline
 * fetches for its collections (playlists, discographies, followed artists' releases, album
 * completion) and what another instance synced stay out of this one flat list. They are still in
 * Albums, Artists, Playlists and search, where a whole record or playlist is the point, and a heart
 * moves any of them in here.
 *
 * A local file counts before it is built: a scanned file at NeedsReview is already yours and has a
 * playable file (the stream endpoint falls back to the source path), and the Inbox is where you act
 * on it, not where you find it.
 *
 * A row shared with you keeps the older rule, every built song, because the shared projection
 * carries no origin and no Spotify date to sort it by (#758).
 *
 * Doing all of this here, rather than letting a chip add or remove rows, is what keeps every chip a
 * pure narrowing of one stated base. It lives here (not in LibraryV2) so the Overview's Library rows
 * count exactly the list they open.
 */
export function isTrackListSong(
  s: ApiSong,
  likedAtOf: (song: ApiSong) => string | null | undefined = (song) => song.likedAtUtc
): boolean {
  if (s.sharedByUserId) return isBuiltSong(s);
  if (isLocalFile(s)) {
    return isBuiltSong(s) || mapEnrichmentStatus(s.enrichmentStatus) === 'needsreview';
  }
  if (!isBuiltSong(s)) return false;
  if (likedAtOf(s) || isSpotifyLiked(s)) return true;
  if (s.originKind === 'Synced' || s.isAlbumFill || s.acquisitionIntent === 'AlbumFill')
    return false;
  return !FETCHED_FOR_A_COLLECTION[s.originSource ?? 'None'];
}

/**
 * The compact tap rule, shared by both clients: a row that is not the loaded song plays the list
 * it sits in, starting from it; the loaded row opens Now Playing instead (resuming it if paused).
 * A tap never pauses and never restarts — the two things a tap on a song you are listening to
 * must not do.
 */
export function tapActionFor(songId: number, loadedId: number | null | undefined): 'play' | 'open' {
  return loadedId != null && loadedId === songId ? 'open' : 'play';
}

/**
 * The filter chips a track list offers.
 *
 * They replaced a set of one-off booleans (`lyricsOnly`, `spotifyOnly`) and the routes /my-music,
 * /liked and the separate "Unreleased" toggle. One keyed vocabulary is what lets the row render
 * itself from a loop, serialise to `?f=`, and report a per-chip count without each chip growing its
 * own field on this module.
 *
 * Two axes are deliberately kept apart even though they read alike: `local` is *where the file came
 * from* (a scan of your source share), while `unreleased` is *what the recording is* (a tracker-
 * confirmed leak, snippet, demo or stem). A local file is very often a released one.
 */
export type ChipKey =
  | 'spotify-liked'
  | 'mh-liked'
  | 'downloaded'
  | 'local'
  | 'added'
  | 'lossless'
  | 'video'
  | 'lyrics'
  | 'unreleased';

/** Display order, which is also the order the chip row renders in. */
export const CHIP_KEYS: readonly ChipKey[] = [
  'spotify-liked',
  'mh-liked',
  'downloaded',
  'local',
  'added',
  'lossless',
  'video',
  'lyrics',
  'unreleased'
];

/**
 * What each chip is called, on the chip, in the phone's "Sort and filter" menu and on the
 * active-filter token. Sentence case and short: the app's own name has no place in a filter
 * ("MusicHoarder Liked" became "Favourites"). The heart has one name everywhere — the Overview's
 * Favourites row, "Add to / Remove from favourites" in the row menu and on the heart — while
 * "Spotify liked" keeps Spotify's own word for its Liked Songs. The ids — and so every `?f=` link —
 * are unchanged; the Android client's CHIP_LABELS mirrors these words.
 */
export const CHIP_LABELS: Record<ChipKey, string> = {
  'spotify-liked': 'Spotify liked',
  'mh-liked': 'Favourites',
  downloaded: 'Downloaded',
  local: 'Local files',
  added: 'Manually added',
  lossless: 'Lossless',
  video: 'Has video',
  lyrics: 'With lyrics',
  unreleased: 'Unreleased'
};

/**
 * The chips an account that is not the library's admin can act on: liked (their own state),
 * lossless format, video and lyrics. The rest is pipeline/origin vocabulary the shared dataset
 * deliberately doesn't carry.
 */
export const FRIEND_CHIP_KEYS: readonly ChipKey[] = ['mh-liked', 'lossless', 'video', 'lyrics'];

export const CHIP_PREDICATES: Record<ChipKey, (s: ApiSong) => boolean> = {
  'spotify-liked': isSpotifyLiked,
  'mh-liked': (s) => Boolean(s.likedAtUtc),
  downloaded: () => false,
  local: isLocalFile,
  added: isAddedByLink,
  lossless: isLosslessSong,
  video: hasMusicVideo,
  lyrics: hasLyrics,
  unreleased: isAnyUnreleasedSong
};

const CHIP_KEY_SET = new Set<string>(CHIP_KEYS);

/** Narrows an unknown string to a chip key — used when reading `?f=` off the URL. */
export function isChipKey(value: string): value is ChipKey {
  return CHIP_KEY_SET.has(value);
}

/**
 * Parse the `?f=` param. Unknown keys are dropped rather than rejected, so an old link (or a chip
 * removed in a later version) degrades to a narrower filter instead of an error page.
 */
export function parseChips(raw: string | null): ChipKey[] {
  if (!raw) return [];
  const seen = new Set<ChipKey>();
  for (const part of raw.split(',')) {
    const key = part.trim();
    if (isChipKey(key)) seen.add(key);
  }
  // Canonical order, so two URLs selecting the same chips serialise identically.
  return CHIP_KEYS.filter((k) => seen.has(k));
}

/** Serialise for `?f=`; empty means the param should be removed entirely. */
export function serializeChips(keys: readonly ChipKey[]): string {
  return CHIP_KEYS.filter((k) => keys.includes(k)).join(',');
}

/** Every active chip must match. See `countFor` for why a dead-end combination is still reachable. */
function applyChips(
  songs: ApiSong[],
  keys: readonly ChipKey[],
  predicates: Record<ChipKey, (s: ApiSong) => boolean> = CHIP_PREDICATES
): ApiSong[] {
  if (keys.length === 0 || songs.length === 0) return songs;
  const active = [...new Set(keys)].map((key) => predicates[key]);
  return songs.filter((song) => active.every((predicate) => predicate(song)));
}

function sameChips(a: readonly ChipKey[], b: readonly ChipKey[]): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i++) {
    if (a[i] !== b[i]) return false;
  }
  return true;
}

/**
 * Per-row caches, keyed by row object identity rather than id. `songsStore` never mutates a row in
 * place (a full refetch swaps in a new array of new objects — see `#lib/stores/songs.svelte.ts`),
 * so `foldedFieldsCache` and `dateKeyCache` entries for `'added'` and `'spotify'` can never go
 * stale while their key is still reachable.
 *
 * `foldedFieldsCache` holds the search index's per-row folded text: the Unicode normalisation in
 * `normalizeForSearch` is most of what folding the whole library costs, and it was being redone
 * from scratch every time `songs` changed, including the very first keystroke, where `searchIndex`
 * below is read for the first time. `dateKeyCache` holds the `'added'` and `'spotify'` sort keys
 * for the same reason — each is up to a few `Date.parse` calls, repeated for every row on every
 * re-sort even when the sort key itself hasn't changed. `'liked'` is cached beside its raw
 * timestamp in `likedDateCache` because local like overrides live in a sidecar map without
 * replacing the row object.
 */
const foldedFieldsCache = new WeakMap<ApiSong, string[]>();
const dateKeyCache = new WeakMap<ApiSong, Partial<Record<'added' | 'spotify', number>>>();
const likedDateCache = new WeakMap<ApiSong, { raw: string | null | undefined; value: number }>();

/** The search index's folded fields for one row, computed once and reused until it is replaced. */
export function cachedSearchFields(s: ApiSong): string[] {
  let fields = foldedFieldsCache.get(s);
  if (fields === undefined) {
    fields = normalizeFields(titleOf(s), artistOf(s), s.album ?? '');
    foldedFieldsCache.set(s, fields);
  }
  return fields;
}

/** One of the immutable date-based sort keys for one row, computed once and reused until replaced. */
function cachedDateKey(s: ApiSong, field: 'added' | 'spotify', compute: () => number): number {
  let entry = dateKeyCache.get(s);
  if (entry === undefined) {
    entry = {};
    dateKeyCache.set(s, entry);
  }
  let value = entry[field];
  if (value === undefined) {
    value = compute();
    entry[field] = value;
  }
  return value;
}

/** Library date-added sort key for one row, cached per song object identity. */
export function cachedAddedTime(s: ApiSong): number {
  return cachedDateKey(s, 'added', () => songAddedTime(s));
}

/** Liked sort key for one row, reusing the parsed timestamp whenever the effective ISO is unchanged. */
function cachedLikedDateKey(
  s: ApiSong,
  likedAtOf: (song: ApiSong) => string | null | undefined
): number {
  const raw = likedAtOf(s);
  const entry = likedDateCache.get(s);
  if (entry !== undefined && entry.raw === raw) return entry.value;
  const value = songLikedTime(s, () => raw);
  likedDateCache.set(s, { raw, value });
  return value;
}

const WARM_SLICE = 300;
let warming = false;

function scheduleIdle(fn: () => void): void {
  if (typeof requestIdleCallback === 'function') requestIdleCallback(fn, { timeout: 200 });
  else setTimeout(fn, 16);
}

/**
 * Pre-fold a row set into {@link foldedFieldsCache} before typing starts, a few hundred rows per
 * idle slice — call this from the search field's focus or pointerdown. Without it, the whole fold
 * happens inside the first keystroke, because `searchIndex` below is a lazy derived that only
 * computes once something reads it. A second call while one is still running is a no-op; the next
 * focus after the songs array changes warms whatever is still uncached.
 */
export function warmSearchCache(songs: readonly ApiSong[]): void {
  if (warming) return;
  warming = true;
  let i = 0;
  const step = () => {
    const end = Math.min(i + WARM_SLICE, songs.length);
    for (; i < end; i++) cachedSearchFields(songs[i]);
    if (i < songs.length) scheduleIdle(step);
    else warming = false;
  };
  scheduleIdle(step);
}

export type TrackListView = ReturnType<typeof createTrackListView>;

/**
 * Filter + sort state for a track list, owned outside the component that renders
 * the rows.
 *
 * The page toolbar and the list are two separate elements of the layout — the
 * toolbar carries the chips and the "X of Y" summary, the list carries the rows
 * and the sortable column headers — but they read and write one set of filters.
 * Keeping that state here (rather than as `$bindable` props) is what lets the
 * toolbar read *derived* values like `sorted.length` and `stats`, and what keeps
 * `toggleSpotifyOnly`'s sort coupling in the same module as `initialSortKey`.
 *
 * Deliberately store-free: this is view state, not playback. Callers own the
 * player side effects (Play / Shuffle), which keeps the module unit-testable
 * without a SvelteKit runtime.
 */
export function createTrackListView(opts: {
  songs: () => ApiSong[];
  searchQuery: () => string;
  /**
   * Active chips. Read-only here on purpose: the URL owns them, so this view derives from `?f=`
   * rather than holding a second copy that could drift from the address bar.
   */
  chips?: () => readonly ChipKey[];
  /** Called with the next chip set when one is pressed. The caller writes it to the URL. */
  onChipsChange?: (next: ChipKey[]) => void;
  /** Live like-timestamp reader (sidecar overlay); defaults to the row's own `likedAtUtc`. */
  likedAtOf?: (song: ApiSong) => string | null | undefined;
  /** Live play-count reader (sidecar overlay); defaults to the row's own `playCount ?? 0`. */
  playCountOf?: (song: ApiSong) => number;
  /** Live device-download predicate (iOS Downloads plugin); defaults to `false`. */
  isDownloaded?: (song: ApiSong) => boolean;
  initialSortKey?: SortKey;
}) {
  const initialSortKey = opts.initialSortKey ?? 'added';
  const likedAtOf = opts.likedAtOf ?? ((song: ApiSong) => song.likedAtUtc);
  const playCountOf = opts.playCountOf ?? ((song) => song.playCount ?? 0);

  // Opened on Spotify Liked, it reads newest save first, as when the chip is pressed.
  let sortKey = $state<SortKey>(
    untrack(() => opts.chips?.() ?? []).includes('spotify-liked') ? 'spotify' : initialSortKey
  );
  let sortDir = $state<'asc' | 'desc'>('desc');

  const songs = $derived(opts.songs());
  const searchQuery = $derived(opts.searchQuery());
  const chips = $derived(opts.chips?.() ?? []);

  let cachedSearchSongs: ApiSong[] | null = null;
  let cachedSearchIndex: SearchEntry<ApiSong>[] | null = null;

  // Folded once per row rather than per keystroke — see `#lib/search/match.ts` for what a query means
  // (every term, any field, punctuation and order ignored). Built from `cachedSearchFields` rather than
  // `indexForSearch` directly, so a row that was already folded (by a previous search, or by
  // `warmSearchCache` before typing started) is reused instead of refolded.
  const searchIndex = $derived.by(() => {
    const currentSongs = songs;
    if (cachedSearchIndex !== null && cachedSearchSongs === currentSongs) {
      return cachedSearchIndex;
    }
    const index = currentSongs.map((song): SearchEntry<ApiSong> => {
      const fields = cachedSearchFields(song);
      return { value: song, fields, haystack: fields.join(' ') };
    });
    cachedSearchSongs = currentSongs;
    cachedSearchIndex = index;
    return index;
  });

  /** Search applied, chips not yet — the base every per-chip count is measured against. */
  const searched = $derived.by(() => {
    const terms = searchTerms(searchQuery);
    if (terms.length === 0) return songs;
    return filterBySearch(searchIndex, terms);
  });

  // The liked and downloaded chips read live overlays, not the row's own (possibly stale) fields.
  const predicates: Record<ChipKey, (s: ApiSong) => boolean> =
    opts.likedAtOf || opts.isDownloaded
      ? {
          ...CHIP_PREDICATES,
          ...(opts.likedAtOf ? { 'mh-liked': (s) => Boolean(likedAtOf(s)) } : {}),
          ...(opts.isDownloaded ? { downloaded: opts.isDownloaded } : {})
        }
      : CHIP_PREDICATES;

  const filtered = $derived(applyChips(searched, chips, predicates));

  const NON_DOWNLOADED_CHIP_KEYS: readonly ChipKey[] = CHIP_KEYS.filter(
    (key) => key !== 'downloaded'
  );

  let cachedCountsSongs: ApiSong[] | null = null;
  let cachedCountsQuery = '';
  let cachedCountsChips: readonly ChipKey[] = [];
  let cachedCountsValue: Record<ChipKey, number> | null = null;

  let cachedDownloadedSongs: ApiSong[] | null = null;
  let cachedDownloadedQuery = '';
  let cachedDownloadedChips: readonly ChipKey[] = [];
  let cachedDownloadedCount: number | null = null;

  /**
   * Per-chip counts for the seven non-download chips computed in one shared pass over `filtered`:
   * every active chip reports `filtered.length` (excluding itself and re-applying is a no-op), and
   * every inactive chip is counted against `filtered` once. Memoized on `(songs, searchQuery, chips)`
   * in addition to `$derived.by` so non-browser runtimes (e.g. SSR/Node tests where `$derived.by`
   * does not memoize outside a render context) also compute counts once. The `downloaded` chip is
   * isolated into its own `$derived.by` below so static chip counts stay memoized even when
   * `opts.isDownloaded` is provided.
   */
  const countsMemoizable = opts.likedAtOf === undefined;
  const chipCounts = $derived.by((): Record<ChipKey, number> => {
    const currentSongs = songs;
    const currentQuery = searchQuery;
    const currentChips = chips;
    const canUseCache =
      countsMemoizable && !(opts.isDownloaded !== undefined && currentChips.includes('downloaded'));
    if (
      canUseCache &&
      cachedCountsValue !== null &&
      cachedCountsSongs === currentSongs &&
      cachedCountsQuery === currentQuery &&
      sameChips(cachedCountsChips, currentChips)
    ) {
      return cachedCountsValue;
    }

    const currentFiltered = filtered;
    const active = new Set(currentChips);
    const counts: Record<ChipKey, number> = {
      'spotify-liked': 0,
      'mh-liked': 0,
      downloaded: 0,
      local: 0,
      added: 0,
      lossless: 0,
      video: 0,
      lyrics: 0,
      unreleased: 0
    };
    const inactive: Array<readonly [ChipKey, (s: ApiSong) => boolean]> = [];
    for (const key of NON_DOWNLOADED_CHIP_KEYS) {
      if (active.has(key)) {
        counts[key] = currentFiltered.length;
      } else {
        inactive.push([key, predicates[key]]);
      }
    }
    if (inactive.length > 0 && currentFiltered.length > 0) {
      for (const song of currentFiltered) {
        for (const [key, predicate] of inactive) {
          if (predicate(song)) counts[key] += 1;
        }
      }
    }

    cachedCountsSongs = currentSongs;
    cachedCountsQuery = currentQuery;
    cachedCountsChips = [...currentChips];
    cachedCountsValue = counts;
    return counts;
  });

  const downloadedCountMemoizable = opts.isDownloaded === undefined;
  const downloadedChipCount = $derived.by((): number => {
    const currentSongs = songs;
    const currentQuery = searchQuery;
    const currentChips = chips;
    if (
      downloadedCountMemoizable &&
      cachedDownloadedCount !== null &&
      cachedDownloadedSongs === currentSongs &&
      cachedDownloadedQuery === currentQuery &&
      sameChips(cachedDownloadedChips, currentChips)
    ) {
      return cachedDownloadedCount;
    }

    const currentFiltered = filtered;
    let count = 0;
    if (currentChips.includes('downloaded')) {
      count = currentFiltered.length;
    } else if (currentFiltered.length > 0) {
      const predicate = predicates.downloaded;
      for (const song of currentFiltered) {
        if (predicate(song)) count += 1;
      }
    }

    cachedDownloadedSongs = currentSongs;
    cachedDownloadedQuery = currentQuery;
    cachedDownloadedChips = [...currentChips];
    cachedDownloadedCount = count;
    return count;
  });

  let cachedSortedSongs: ApiSong[] | null = null;
  let cachedSortedKey: SortKey | null = null;
  let cachedSortedDir: 'asc' | 'desc' | null = null;
  let cachedSortedAll: ApiSong[] | null = null;

  /**
   * The full library sorted by the active column and direction, independent of the search query
   * and filter chips. Because `Array.prototype.sort` is stable and `filtered` is a subsequence of
   * `songs`, filtering `sortedAll` preserves the exact same order as sorting `filtered`, without
   * repeating an O(N log N) `Intl.Collator` sort on every keystroke or chip toggle.
   */
  const sortedAll = $derived.by(() => {
    const currentSongs = songs;
    // Read once: a rune read inside the comparator is a tracked read per comparison.
    const key = sortKey;
    const dir = sortDir;
    const asc = dir === 'asc';
    const liveOverlaySort =
      (key === 'playCount' && opts.playCountOf !== undefined) ||
      (key === 'liked' && opts.likedAtOf !== undefined);
    if (
      !liveOverlaySort &&
      cachedSortedAll !== null &&
      cachedSortedSongs === currentSongs &&
      cachedSortedKey === key &&
      cachedSortedDir === dir
    ) {
      return cachedSortedAll;
    }

    // null = "not known for this track" (only Match today); those always sort last.
    const pick = (s: ApiSong): string | number | null => {
      switch (key) {
        case 'title':
          return titleOf(s).toLowerCase();
        case 'artist':
          return artistOf(s).toLowerCase();
        case 'album':
          return (s.album ?? '').toLowerCase();
        case 'year':
          return s.year ?? 0;
        case 'size':
          return s.fileSizeBytes ?? 0;
        case 'dur':
          return s.durationSeconds ?? 0;
        case 'match':
          return matchValue(s);
        case 'playCount':
          return playCountOf(s);
        case 'bitrate':
          return typeof s.bitRate === 'number' && s.bitRate > 0 ? s.bitRate : null;
        case 'liked':
          return cachedLikedDateKey(s, likedAtOf);
        case 'spotify':
          return cachedDateKey(s, 'spotify', () => spotifyAddedTime(s));
        case 'added':
        default:
          return cachedDateKey(s, 'added', () => songAddedTime(s));
      }
    };
    const deterministicTieBreak = key === 'playCount' || key === 'bitrate';
    const keyed = currentSongs.map((song) => ({ song, key: pick(song) }));
    keyed.sort(({ song: a, key: av }, { song: b, key: bv }) => {
      let cmp = 0;
      if (av == null || bv == null) {
        cmp = av == null ? (bv == null ? 0 : 1) : -1;
      } else if (typeof av === 'string' && typeof bv === 'string') {
        const c = textCollator.compare(av, bv);
        cmp = asc ? c : -c;
      } else {
        cmp = asc ? (av as number) - (bv as number) : (bv as number) - (av as number);
      }
      if (cmp !== 0 || !deterministicTieBreak) return cmp;
      const byTitle = textCollator.compare(titleOf(a).toLowerCase(), titleOf(b).toLowerCase());
      return byTitle !== 0 ? byTitle : a.id - b.id;
    });
    const result = keyed.map((k) => k.song);
    if (!liveOverlaySort) {
      cachedSortedSongs = currentSongs;
      cachedSortedKey = key;
      cachedSortedDir = dir;
      cachedSortedAll = result;
    }
    return result;
  });

  const sorted = $derived.by(() => {
    const currentFiltered = filtered;
    const allSorted = sortedAll;
    if (currentFiltered === songs) return allSorted;
    if (currentFiltered.length === 0) return [];
    const kept = new Set(currentFiltered);
    return allSorted.filter((s) => kept.has(s));
  });

  const stats = $derived.by(() => ({
    count: filtered.length,
    totalSec: filtered.reduce((n, s) => n + (s.durationSeconds ?? 0), 0),
    totalBytes: filtered.reduce((n, s) => n + (s.fileSizeBytes ?? 0), 0)
  }));

  return {
    get songs() {
      return songs;
    },
    get searchQuery() {
      return searchQuery;
    },
    get sortKey() {
      return sortKey;
    },
    get sortDir() {
      return sortDir;
    },
    get chips() {
      return chips;
    },
    get filtered() {
      return filtered;
    },
    get sorted() {
      return sorted;
    },
    get stats() {
      return stats;
    },
    get albumCount() {
      return new Set(songs.map((s) => albumKeyForSong(s))).size;
    },
    get hasFilters() {
      return chips.length > 0;
    },

    /**
     * How many rows this chip would leave, measured against the list already narrowed by the search
     * box and every *other* active chip.
     *
     * That framing is what makes plain AND safe to expose: an inactive chip's count is exactly what
     * you get by pressing it, and a combination with no overlap (Local files + Manually added — one
     * is scanned, the other downloaded) reads 0 before you press it rather than after. An active
     * chip's count is the current result count, since excluding itself and re-applying is a no-op.
     */
    countFor(key: ChipKey): number {
      return key === 'downloaded' ? downloadedChipCount : chipCounts[key];
    },

    isChipActive(key: ChipKey): boolean {
      return chips.includes(key);
    },

    /**
     * The Spotify Liked chip carries its own order: newest save first, matching how the tracks appear
     * in Spotify itself. Releasing it restores the list's normal ordering rather than leaving the user
     * on a sort key nothing else can reach.
     */
    toggleChip(key: ChipKey) {
      const next = chips.includes(key)
        ? chips.filter((k) => k !== key)
        : CHIP_KEYS.filter((k) => k === key || chips.includes(k));
      syncSpotifySort(next);
      opts.onChipsChange?.(next);
    },

    /** A column header click: a new key starts in its natural direction, the same key flips. */
    toggleSort(k: SortKey) {
      if (sortKey === k) {
        sortDir = sortDir === 'asc' ? 'desc' : 'asc';
      } else {
        sortKey = k;
        sortDir = defaultSortDir(k);
      }
    },

    /**
     * A "Sort by" menu pick. Unlike a header click, choosing the key that is already checked
     * leaves the direction alone — the menu has its own Ascending/Descending items for that, and
     * a menu item that silently reverses the list would read as broken.
     */
    setSortKey(k: SortKey) {
      if (sortKey === k) return;
      sortKey = k;
      sortDir = defaultSortDir(k);
    },

    setSortDir(dir: 'asc' | 'desc') {
      sortDir = dir;
    },

    /** Drops every chip, restoring the default sort if Spotify Liked was one of them. */
    clearFilters() {
      syncSpotifySort([]);
      opts.onChipsChange?.([]);
    }
  };

  /** Only fires on a transition, so an unrelated chip press never disturbs a chosen sort. */
  function syncSpotifySort(next: readonly ChipKey[]) {
    const wanted = next.includes('spotify-liked');
    if (wanted === chips.includes('spotify-liked')) return;
    sortKey = wanted ? 'spotify' : initialSortKey;
    sortDir = 'desc';
  }
}

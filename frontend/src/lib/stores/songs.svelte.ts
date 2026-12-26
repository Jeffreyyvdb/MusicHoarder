/**
 * Shared songs store — owns the full `ApiSong[]` dataset plus the live
 * SSE-driven refresh, so any route can resolve a song
 * (e.g. the global Now Playing overlay opened from the MiniPlayer off-Library).
 *
 * Rows are plain objects replaced on refresh. Likes and plays are read through
 * likedAtOf and playStatsOf. `startLive`/`stopLive` are ref-counted: the
 * progress stream stays alive until the last consumer releases it.
 */

import { offlineStore } from './offline.svelte.ts';
import { untrack } from 'svelte';
import { openProgressStream, type ProgressSnapshot } from '#lib/api/overview.ts';
import {
  applySongChanges,
  buildArtistGroups,
  buildDecadeGroups,
  buildGenreGroups,
  currentGrantors,
  fetchAlbums,
  fetchAlbumsIfChanged,
  fetchSongsIfChanged,
  hydrateAlbums,
  isListOf,
  likeSong,
  mapEnrichmentStatus,
  rateSong,
  rememberGrantors,
  rememberSongs,
  unlikeSong,
  type AlbumQuery,
  type AlbumSummaryDto,
  type ApiSong,
  type Grantor,
  type NormalizedEnrichmentStatus,
  type SongChanges
} from '#lib/api/songs.ts';
import { isBuiltSong } from '#lib/album-sections.ts';
import { isTrackListSong } from '#lib/track-list-view.svelte.ts';

/**
 * Every row the caller may see. `$state.raw`: the rows are plain objects and the array is replaced,
 * never edited in place — a deep proxy over thousands of rows of seventy fields put a trap, and
 * a signal per field read, between every filter, sort and render and the data. Local plays and
 * likes live in sidecar maps ({@link playStats}, {@link likeOverrides}) beside the rows so tapping
 * a heart or starting a track does not replace the array or cascade across every derived view.
 */
let songs = $state.raw<ApiSong[]>([]);
/**
 * The album cards the server grouped, still as it sent them. Kept apart from {@link albums} so a
 * like or play can re-join against the current rows without another request.
 */
let albumDtos = $state.raw<AlbumSummaryDto[]>([]);
/** Cards for the song-detail panel: every song, per folder, unmerged. Loaded on first use. */
let detailAlbumDtos = $state.raw<AlbumSummaryDto[]>([]);
let detailAlbumsRequested = false;
/**
 * Where the detail cards stand. 'loaded' sticks through a background refresh (and a failed one:
 * the cards already held are still right enough), so the panel's "not in your library view" can
 * trust it; 'error' is only a first load that failed, which the panel offers to retry.
 */
export type DetailAlbumsState = 'idle' | 'loading' | 'loaded' | 'error';
let detailAlbumsState = $state<DetailAlbumsState>('idle');
let detailAlbumsGen = 0;
let detailAlbumsPromise: Promise<void> | null = null;
/** The query behind {@link detailAlbumDtos}: every song, per folder, unmerged. */
const DETAIL_ALBUMS: AlbumQuery = { builtOnly: false, merge: false };
/**
 * The validator (ETag) each list arrived with, sent back on the next load so the server can answer
 * "unchanged", or for the songs with only the rows that changed, instead of the whole list — most
 * refreshes of a library find little or nothing new, and used to download and re-render every row
 * to learn that.
 *
 * One rule keeps them honest: **a validator is only ever set in the same statement block as the
 * rows it came with, and is dropped the moment the store's copy stops being those rows** — on
 * sign-out ({@link reset}). Local plays and likes are layered beside the rows ({@link playStats},
 * {@link likeOverrides}), and a row replaced here or left behind on purpose has the server's own
 * in {@link serverRows}. So a non-null validator always means "the array held, with those rows put
 * back, is exactly what the server sent under this tag", and a load with nothing held asks for the
 * list outright. Memory only, like the rows: a reload or another account starts with none.
 */
let songsEtag: string | null = null;
/**
 * The server's row for each song whose row in {@link songs} is another one: patched here
 * ({@link applySongPatch}), or changed on the server in nothing but what is shown from beside the
 * rows, which is no reason to replace the array (see {@link applyChanges}).
 */
let serverRows: ReadonlyMap<number, ApiSong> = new Map();
/** Moves with every play and patch noted here; an "unchanged" asked for before one is out of date. */
let localChanges = 0;
let albumsEtag: string | null = null;
let detailAlbumsEtag: string | null = null;
/**
 * Who shared the rows in {@link songs}. Lives HERE, as a rune, rather than in `api-client`:
 * that module is a plain `.ts` file, so its module-level copy cannot be reactive, and a
 * `$derived` reading it would compute once before the first fetch resolves and then stay clean
 * forever — the "shared by X" header would simply never appear on a cold load.
 */
let grantors = $state<Grantor[]>([]);

/** What a play changes about a song. */
export type PlayStats = Pick<ApiSong, 'playCount' | 'lastPlayedAtUtc'>;
/**
 * Plays counted here since the rows were fetched, by song id; read through {@link playStatsOf}.
 * They are kept beside the rows rather than patched into them, because a patch replaces
 * {@link songs}, and everything derived from the list then re-derives: the built and Tracks cuts,
 * the artist groups, every mounted list's sort. That was a tenth of a second on a phone with
 * 10,000 songs, at every track start, for two fields that only the Overview's shelves and the
 * palette's "recently played" read. `$state.raw`, and replaced like the rows.
 */
let playStats = $state.raw<ReadonlyMap<number, PlayStats>>(new Map());
/**
 * Likes toggled here since the rows were fetched, by song id; read through {@link likedAtOf}.
 * Kept beside {@link songs} for the same reason as {@link playStats}: replacing the full array on
 * every heart tap forced two full-library derived recomputations (~100 ms on 10,000-song mobile
 * libraries) and invalidated `songsEtag` even on failed or reverted likes.
 */
let likeOverrides = $state.raw<ReadonlyMap<number, string | null>>(new Map());
/**
 * Star ratings set here since the rows were fetched, by song id; read through {@link ratingOf}.
 * Kept beside {@link songs} for the same reason as {@link likeOverrides} and {@link playStats}.
 */
let ratingOverrides = $state.raw<ReadonlyMap<number, number | null>>(new Map());
/** Bumped only when a like override flips a song's `isTrackListSong` membership. */
let trackListMembershipVersion = $state(0);
/** Bumped only after a like/unlike is confirmed by the server (never on optimistic tap or revert). */
let confirmedLikesRevision = $state(0);
/** Incremented on `reset()` so an in-flight `toggleLike` from a prior session cannot write back. */
let resetGen = 0;
/**
 * Plays noted and not shown yet. The player notes a play right after `play()`, and whatever that
 * changed would re-derive in the same task, ahead of the browser asking for the audio. So a play
 * is only written down there, and the views that show it catch up once the song is under way.
 */
let pendingPlays: { id: number; at: string }[] = [];
let playsTimer: ReturnType<typeof setTimeout> | null = null;
/** How long after a track starts its play is shown: long enough for the sound to have started. */
const PLAY_SHOWN_AFTER_MS = 1000;

let isLoading = $state(false);
let error = $state<string | null>(null);
let hasLoaded = false;
/**
 * {@link hasLoaded} for a reader that waits on it. Kept apart because `revalidate` and
 * `ensureLoaded` run inside page effects, and reading a reactive flag there would run those
 * effects again on every load and on sign-out.
 */
let loadedSignal = $state(false);
/** When the last successful load landed (epoch ms) — what {@link revalidate} measures against. */
let loadedAt = 0;
/** Loads in flight, silent ones included, so a page opening mid-load does not start another. */
let loadsInFlight = 0;

/**
 * How long a loaded library is trusted when a page opens. Opening the Overview, Tracks or an album
 * used to download the whole library again and re-render every row — on a phone, most of what
 * moving between those pages cost, and a stall just as you started to scroll. The live stream
 * still refreshes it as soon as the pipeline builds something; this only decides whether a page
 * visit asks again.
 */
const REVALIDATE_AFTER_MS = 30_000;

/** Both lists as asked for in one round trip, each naming the copy held. */
async function askForLists() {
  const asked = localChanges;
  const session = resetGen;
  // Two views of the same library, so fetching them together keeps the album cards from
  // describing a song list that has already moved on.
  const [loaded, grouped] = await Promise.all([
    fetchSongsIfChanged(songsEtag),
    fetchAlbumsIfChanged({}, albumsEtag)
  ]);
  return { loaded, grouped, asked, session };
}

/**
 * Whether the answers can be applied to what the store holds now. None can after a sign-out: they
 * are the account's that left. Before one, rows always can. "Unchanged" and a change are about the
 * copy whose validator was sent, so they only count while that is still the copy held: another load
 * landing while the request was out leaves them describing rows the store no longer has.
 */
function stillApply({
  loaded,
  grouped,
  asked,
  session
}: Awaited<ReturnType<typeof askForLists>>): boolean {
  if (session !== resetGen) return false;
  if (grouped.notModified && grouped.etag !== albumsEtag) return false;
  if (loaded.notModified) return loaded.etag === songsEtag && asked === localChanges;
  return !('changes' in loaded) || (loaded.changes.since === songsEtag && asked === localChanges);
}

/** The rows as the server sent them under {@link songsEtag}. */
function rowsAsSent(): ApiSong[] {
  return serverRows.size === 0 ? songs : songs.map((song) => serverRows.get(song.id) ?? song);
}

/** Replace the rows, and drop what was layered over the ones that go: the server's truth again. */
function replaceSongs(next: ApiSong[]): void {
  songs = next;
  serverRows = new Map();
  forgetPlays();
  forgetLikes();
  forgetRatings();
}

/** More changed songs than this are not compared one by one to spare the views a change. */
const MAX_COMPARED = 50;

/** Everything a row shows that is not shown from beside the rows, as one comparable value. */
function shownFromRow(song: ApiSong): string {
  const {
    playCount: _plays,
    lastPlayedAtUtc: _played,
    likedAtUtc: _liked,
    rating: _rating,
    ...rest
  } = song;
  return JSON.stringify(rest);
}

/**
 * Apply what the server says changed. When that is nothing a view reads from the rows (a play, or a
 * like already shown here), the array stays and the new counts go beside it, as they do for a play
 * noted here: replacing it would derive the whole library again.
 *
 * False, with nothing applied, when the outcome is not the list the server counted.
 */
function applyChanges(changes: SongChanges): boolean {
  const { songs: changed, at, removed } = changes;
  const latest = new Map(serverRows);
  for (const row of changed) latest.set(row.id, row);
  const shown = new Map<number, ApiSong>();
  if (latest.size + likeOverrides.size + ratingOverrides.size <= MAX_COMPARED) {
    for (const id of [...latest.keys(), ...likeOverrides.keys(), ...ratingOverrides.keys()]) {
      const song = findSong(id);
      if (song) shown.set(id, song);
    }
  }
  const sameRows =
    removed.length === 0 &&
    changed.every((row, i) => songs[at[i]]?.id === row.id) &&
    [...serverRows].every(([id, before]) => {
      const song = shown.get(id);
      return song !== undefined && shownFromRow(song) === shownFromRow(before);
    }) &&
    [...latest].every(([id, row]) => {
      const song = shown.get(id);
      return song !== undefined && shownFromRow(song) === shownFromRow(row);
    }) &&
    [...latest.keys(), ...likeOverrides.keys(), ...ratingOverrides.keys()].every((id) => {
      const song = shown.get(id);
      if (!song) return false;
      const s = latest.get(id) ?? song;
      return likedAtOf(song) === (s.likedAtUtc ?? null) && ratingOf(song) === (s.rating ?? null);
    });

  const next = sameRows ? songs : applySongChanges(rowsAsSent(), changes);
  if (!isListOf(next, changes)) return false;
  if (sameRows) {
    serverRows = latest;
    showServerPlays();
    if (changes.grantors) rememberGrantors(changes.grantors);
  } else {
    replaceSongs(next);
    rememberSongs(songs, changes.grantors);
  }
  if (changes.grantors) grantors = changes.grantors;
  songsEtag = changes.etag;
  return true;
}

/**
 * The rows held are current. Leaves the array alone on purpose: replacing it, even with equal rows,
 * would recompute every view derived from it and re-render every row on screen. Only a row patched
 * here goes back to the server's.
 */
function confirmRows(): void {
  const patched = [...serverRows].some(([id, row]) => {
    const song = findSong(id);
    return !song || shownFromRow(song) !== shownFromRow(row);
  });
  if (patched) {
    songs = rowsAsSent();
    serverRows = new Map();
  }
  showServerPlays();
}

/** Drop the plays counted here in favour of the server's counts. */
function showServerPlays(): void {
  forgetPlays();
  if (serverRows.size === 0) return;
  playStats = new Map(
    [...serverRows].map(([id, { playCount, lastPlayedAtUtc }]) => [
      id,
      { playCount, lastPlayedAtUtc }
    ])
  );
}

/** Whether the answer was applied. If not, the next request names no rows and gets the whole list. */
function applySongs(loaded: Awaited<ReturnType<typeof fetchSongsIfChanged>>): boolean {
  if (loaded.notModified) {
    confirmRows();
  } else if ('changes' in loaded) {
    if (!applyChanges(loaded.changes)) {
      songsEtag = null;
      return false;
    }
  } else {
    if (loaded.grantors !== undefined) rememberSongs(loaded.data, loaded.grantors);
    replaceSongs(loaded.data);
    songsEtag = loaded.etag;
    grantors = loaded.grantors ?? currentGrantors();
  }
  return true;
}

async function loadSongs(opts?: { silent?: boolean }): Promise<void> {
  if (offlineStore.bundled) return;
  const session = resetGen;
  loadsInFlight += 1;
  try {
    if (!opts?.silent) isLoading = true;
    let answer = await askForLists();
    if (session !== resetGen || offlineStore.bundled) return;
    // An answer that no longer applies is asked for again, naming whatever is held by now.
    // After a sign-out or offline restore, stop instead of fetching while signed out.
    while (!stillApply(answer) || !applySongs(answer.loaded)) {
      if (session !== resetGen || offlineStore.bundled) return;
      answer = await askForLists();
      if (session !== resetGen || offlineStore.bundled) return;
    }
    const { grouped } = answer;
    if (!grouped.notModified) {
      albumDtos = grouped.data;
      albumsEtag = grouped.etag;
    }
    if (detailAlbumsRequested) void loadDetailAlbums();
    hasLoaded = true;
    loadedSignal = true;
    loadedAt = Date.now();
    error = null;
  } catch (err) {
    if (session === resetGen) {
      error = err instanceof Error ? err.message : 'Failed to load library';
    }
  } finally {
    if (session === resetGen) {
      loadsInFlight -= 1;
      if (!opts?.silent) isLoading = false;
    }
  }
}

/**
 * A library page opened: load the library when there is none yet, refresh it in the background
 * when the copy held is older than {@link REVALIDATE_AFTER_MS}, and otherwise use it as it is.
 */
function revalidate(): void {
  if (loadsInFlight > 0) return;
  if (!hasLoaded) void loadSongs();
  else if (Date.now() - loadedAt >= REVALIDATE_AFTER_MS) void loadSongs({ silent: true });
}

/**
 * Applies an optimistic/confirmed partial update to a single song row in memory. The next refresh
 * brings the authoritative projection: the row as the server sent it is kept in {@link serverRows}.
 */
function applySongPatch(songId: number, patch: Partial<ApiSong>): void {
  const index = songs.findIndex((s) => s.id === songId);
  if (index === -1) return;
  const next = [...songs];
  if (!serverRows.has(songId)) serverRows = new Map(serverRows).set(songId, next[index]);
  next[index] = { ...next[index], ...patch };
  songs = next;
  localChanges += 1;
  albumsEtag = null;
  detailAlbumsEtag = null;
}

async function loadDetailAlbums(): Promise<void> {
  const gen = ++detailAlbumsGen;
  if (detailAlbumsState !== 'loaded') detailAlbumsState = 'loading';
  const promise = (async () => {
    try {
      const loaded = await fetchAlbumsIfChanged(DETAIL_ALBUMS, detailAlbumsEtag);
      if (gen !== detailAlbumsGen) return; // a newer request (or a sign-out) superseded this one
      // Only this function and reset() touch the detail cards, and both move the generation — so an
      // "unchanged" that gets past the line above is about the cards still held.
      if (!loaded.notModified) {
        detailAlbumDtos = loaded.data;
        detailAlbumsEtag = loaded.etag;
      }
      detailAlbumsState = 'loaded';
    } catch {
      if (gen !== detailAlbumsGen) return;
      // The library grid is unaffected either way; the panel says so and offers a retry.
      if (detailAlbumsState !== 'loaded') detailAlbumsState = 'error';
    } finally {
      if (gen === detailAlbumsGen) detailAlbumsPromise = null;
    }
  })();
  detailAlbumsPromise = promise;
  return promise;
}

/** Fetch once if we have no data yet and aren't already loading. */
function ensureLoaded(): void {
  if (hasLoaded || isLoading) return;
  void loadSongs();
}

// ── live refresh (ref-counted) ───────────────────────────────────────────────
let liveRefCount = 0;
let liveCleanup: (() => void) | null = null;
let refreshTimer: ReturnType<typeof setTimeout> | null = null;
let lastBuilt = -1;
let sawActive = false;
/**
 * How long the stream stays open once the last page lets go of it. Moving between library pages
 * releases it and takes it straight back; closing it in between made every such move reopen it,
 * and a reopened stream's first snapshot refetches the whole library a few seconds later.
 */
const LIVE_LINGER_MS = 10_000;
const REOPEN_MS = 2_000;
let reopenTimer: ReturnType<typeof setTimeout> | null = null;
let lingerTimer: ReturnType<typeof setTimeout> | null = null;

function scheduleSongRefresh(): void {
  if (refreshTimer) return;
  refreshTimer = setTimeout(() => {
    refreshTimer = null;
    void loadSongs({ silent: true });
  }, 3000);
}

function openStream(): void {
  if (offlineStore.bundled) return;
  if (liveCleanup) return;
  // lastBuilt is kept across a reopen: what was built while the stream was closed still shows up
  // as a change, and a stream that reopens onto the same count refetches nothing.
  sawActive = false;
  liveCleanup = openProgressStream(
    (snap: ProgressSnapshot) => {
      if (lastBuilt === -1) {
        // The first snapshot this document sees is where the count stands, not a change to it.
        // Treating it as one refetched the whole library a few seconds after every page load.
        lastBuilt = snap.built;
      } else if (snap.built !== lastBuilt) {
        lastBuilt = snap.built;
        sawActive = true;
        scheduleSongRefresh();
      }
      if (snap.isComplete && sawActive) {
        sawActive = false;
        scheduleSongRefresh();
      }
    },
    () => {
      liveCleanup = null;
      if (sawActive) {
        sawActive = false;
        void loadSongs({ silent: true });
      }
      // The server closes the stream when a job completes, and a dropped connection closes it too:
      // a page still open wants the next job as well.
      if (liveRefCount > 0 && !reopenTimer) {
        reopenTimer = setTimeout(() => {
          reopenTimer = null;
          if (liveRefCount > 0) openStream();
        }, REOPEN_MS);
      }
    }
  );
}

function startLive(): void {
  liveRefCount += 1;
  if (lingerTimer) {
    clearTimeout(lingerTimer);
    lingerTimer = null;
  }
  if (liveRefCount === 1) openStream();
}

function stopLive(): void {
  liveRefCount = Math.max(0, liveRefCount - 1);
  if (liveRefCount > 0 || lingerTimer) return;
  lingerTimer = setTimeout(() => {
    lingerTimer = null;
    if (liveRefCount === 0) closeLive();
  }, LIVE_LINGER_MS);
}

function closeLive(): void {
  if (reopenTimer) {
    clearTimeout(reopenTimer);
    reopenTimer = null;
  }
  if (refreshTimer) {
    clearTimeout(refreshTimer);
    refreshTimer = null;
    loadedAt = 0; // the change it was for is still owed to the next visit
  }
  if (liveCleanup) {
    liveCleanup();
    liveCleanup = null;
  }
}

// ── likes + plays (optimistic local mutation) ────────────────────────────────

function findSong(id: number): ApiSong | undefined {
  return viewHolds > 0 ? untrack(() => songsById.get(id)) : songs.find((s) => s.id === id);
}

/**
 * A song's effective liked timestamp, including local toggles since its row was fetched.
 * The row's own `likedAtUtc` goes stale at the first heart tap, so read this instead.
 */
function likedAtOf(song: Pick<ApiSong, 'id' | 'likedAtUtc'>): string | null {
  const override = likeOverrides.get(song.id);
  return override !== undefined ? override : (song.likedAtUtc ?? null);
}

/** Update `likeOverrides` for one song and bump `trackListSongs` only if membership flipped. */
function applyLikeOverride(song: ApiSong, value: string | null, remove = false): void {
  const wasInTrackList = isTrackListSong(song, likedAtOf);
  const next = new Map(likeOverrides);
  if (remove) next.delete(song.id);
  else next.set(song.id, value);
  likeOverrides = next;
  const isInTrackList = isTrackListSong(song, likedAtOf);
  if (wasInTrackList !== isInTrackList) trackListMembershipVersion += 1;
}

/** Drop local like overrides: the rows they were layered on top of are gone. */
function forgetLikes(): void {
  if (likeOverrides.size > 0) likeOverrides = new Map();
}

/**
 * A song's effective 1–5 star rating, including local updates since its row was fetched.
 * The row's own `rating` goes stale at the first click, so read this instead.
 */
function ratingOf(song: Pick<ApiSong, 'id' | 'rating'>): number | null {
  const override = ratingOverrides.get(song.id);
  return override !== undefined ? override : (song.rating ?? null);
}

function applyRatingOverride(songId: number, value: number | null, remove = false): void {
  const next = new Map(ratingOverrides);
  if (remove) next.delete(songId);
  else next.set(songId, value);
  ratingOverrides = next;
}

/** Drop local rating overrides: the rows they were layered on top of are gone. */
function forgetRatings(): void {
  if (ratingOverrides.size > 0) ratingOverrides = new Map();
}

/** Sequence counter per song so only the latest rating click reconciles. */
const ratingUpdates = new Map<number, number>();

/**
 * Set or clear (null) a song's 1–5 star rating. Updates {@link ratingOverrides} optimistically,
 * reconciles with the server response on success, and restores the previous override on failure.
 */
async function setRating(id: number, rating: number | null): Promise<void> {
  const song = findSong(id);
  if (!song) return;
  const gen = resetGen;
  const hadOverride = ratingOverrides.has(id);
  const previousOverride = ratingOverrides.get(id) ?? null;
  const seq = (ratingUpdates.get(id) ?? 0) + 1;
  ratingUpdates.set(id, seq);
  applyRatingOverride(id, rating);
  try {
    const result = await rateSong(id, rating);
    if (gen !== resetGen || ratingUpdates.get(id) !== seq) return;
    applyRatingOverride(id, result.rating);
  } catch (err) {
    if (gen === resetGen && ratingUpdates.get(id) === seq) {
      applyRatingOverride(id, previousOverride, !hadOverride);
    }
    throw err;
  }
}

/** How often each song's heart was tapped, so only the last tap's answer counts. */
const likeToggles = new Map<number, number>();

/**
 * Toggle a song's liked state. Updates {@link likeOverrides} optimistically (leaving `songs` and
 * `songsEtag` untouched so full-library deriveds stay cached), reconciles the server timestamp on
 * success, and restores the previous override on failure — callers surface the thrown error (e.g.
 * demo read-only) however they like.
 */
async function toggleLike(id: number): Promise<void> {
  const song = findSong(id);
  if (!song) return;
  const gen = resetGen;
  const hadOverride = likeOverrides.has(id);
  const previousOverride = likeOverrides.get(id) ?? null;
  const previous = likedAtOf(song);
  const liking = !previous;
  const toggle = (likeToggles.get(id) ?? 0) + 1;
  likeToggles.set(id, toggle);
  applyLikeOverride(song, liking ? new Date().toISOString() : null);
  try {
    const result = liking ? await likeSong(id) : await unlikeSong(id);
    // Toggled again since: that answer, not this one, says how it stands.
    if (gen !== resetGen || likeToggles.get(id) !== toggle) return;
    const current = findSong(id);
    if (!current) return;
    applyLikeOverride(current, result.likedAtUtc);
    confirmedLikesRevision += 1;
    // Liking an album-fill track promotes it to "yours", which can move the album's added-date and
    // so its place in "Recently added". That rule is the server's now, so ask it again rather than
    // keeping a second copy here — it is one small request, and only on a real like.
    if (current.acquisitionIntent === 'AlbumFill' || current.isAlbumFill) void refreshAlbums();
  } catch (err) {
    if (gen === resetGen && likeToggles.get(id) === toggle) {
      const current = findSong(id);
      if (current) applyLikeOverride(current, previousOverride, !hadOverride);
    }
    throw err;
  }
}

/** Re-fetch just the album cards, leaving the song rows (and their overlays) alone. */
async function refreshAlbums(): Promise<void> {
  if (offlineStore.bundled) return;
  const gen = resetGen;
  try {
    const fresh = await fetchAlbums();
    if (gen !== resetGen || offlineStore.bundled) return;
    albumDtos = fresh;
    // Fetched without a validator; the one held came with the cards this just replaced.
    albumsEtag = null;
    if (detailAlbumsRequested) await loadDetailAlbums();
  } catch {
    // Keep the cards we have; the next full refresh reconciles.
  }
}

/**
 * Reflect a play reported by the player without waiting for the next full refetch. Called as a
 * track starts, so it does no more there than write the play down (see {@link pendingPlays}).
 */
function notePlayed(id: number): void {
  // A track that is not a row here (one streamed through a share link) has no count to show, and
  // the rows stay exactly what the server sent: there is nothing to write down, and nothing that
  // should cost them their validator and the next refresh a download of the whole list. Looked
  // up untracked: this runs in whatever started the track, and must not tie it to the song list.
  if (!untrack(() => findSong(id))) return;
  pendingPlays.push({ id, at: new Date().toISOString() });
  playsTimer ??= setTimeout(showPlays, PLAY_SHOWN_AFTER_MS);
  // The rows stay what the server sent, so their validator does too. Any later answer, "unchanged"
  // included, puts the server's own count back: it is the only one there is when the report of
  // this play was refused (the demo account) or never arrived.
  localChanges += 1;
}

/** Count the plays noted since the last time, in one change. */
function showPlays(): void {
  playsTimer = null;
  const plays = pendingPlays;
  pendingPlays = [];
  const next = new Map(playStats);
  let counted = false;
  for (const { id, at } of plays) {
    const song = findSong(id);
    if (!song) continue; // not a row of this library (a share link's track): nothing shows it
    const before = next.get(id) ?? song;
    next.set(id, { playCount: (before.playCount ?? 0) + 1, lastPlayedAtUtc: at });
    counted = true;
  }
  if (counted) playStats = next;
}

/** Drop the plays counted here: the rows they were counted on top of are gone. */
function forgetPlays(): void {
  if (playsTimer) {
    clearTimeout(playsTimer);
    playsTimer = null;
  }
  pendingPlays = [];
  if (playStats.size > 0) playStats = new Map();
}

/**
 * A song's play count and last play, including the plays counted here since its row was fetched.
 * The row's own two fields are the server's and go stale at the first play, so read these instead.
 */
function playStatsOf(song: Pick<ApiSong, 'id' | 'playCount' | 'lastPlayedAtUtc'>): PlayStats {
  return playStats.get(song.id) ?? song;
}

/**
 * Drop all cached data and tear down the live stream. The `(app)` group runs
 * SSR-off, so this module is a singleton that survives a logout → login in the
 * same tab; without this the next user briefly sees the previous session's
 * songs/albums until a refetch lands. Call on sign-out (see `signOutAndReset`).
 */
function reset(): void {
  resetGen += 1;
  replaceSongs([]);
  albumDtos = [];
  detailAlbumDtos = [];
  // With the rows go their validators: a load after this must ask for the lists outright, and an
  // "unchanged" still on its way back must find nothing here that it could be about.
  songsEtag = null;
  albumsEtag = null;
  detailAlbumsEtag = null;
  detailAlbumsRequested = false;
  detailAlbumsState = 'idle';
  detailAlbumsGen += 1;
  detailAlbumsPromise = null;
  grantors = [];
  isLoading = false;
  loadsInFlight = 0;
  error = null;
  hasLoaded = false;
  loadedSignal = false;
  loadedAt = 0;
  liveRefCount = 0;
  lastBuilt = -1;
  sawActive = false;
  if (lingerTimer) {
    clearTimeout(lingerTimer);
    lingerTimer = null;
  }
  closeLive();
}

/**
 * Song rows by id, rebuilt whenever the dataset changes. The values are the store's own `$state`
 * proxies, which is what lets an album view see a heart tap without a refetch.
 */
const songsById = $derived(new Map(songs.map((song) => [song.id, song])));

const albums = $derived(hydrateAlbums(albumDtos, songsById));
const detailAlbums = $derived(hydrateAlbums(detailAlbumDtos, songsById));

// The library's shared cuts, read by the Overview, the Library tabs and the command palette alike.
// Filtering or grouping the whole library reads every row through its `$state` proxy, which is the
// bulk of what a page costs to open once a library runs to thousands of songs — so it is done once
// here, not once per page visit. They are only reused while something watches them, though: Svelte
// recomputes a derived that nothing is subscribed to on every read, and a page's effects are torn
// down as you leave it. `retainViews` is that watcher, held by the app shell for as long as it lives.
/** Songs built into the library — what the album and artist grids are made of. */
const builtSongs = $derived(songs.filter(isBuiltSong));
/** What My tracks covers (see `isTrackListSong`). */
const trackListSongs = $derived.by(() => {
  void trackListMembershipVersion;
  // Read `likeOverrides` untracked so standard track likes (which do not change membership) do not
  // re-filter the entire library; membership-changing likes bump `trackListMembershipVersion`.
  const overrides = untrack(() => likeOverrides);
  const likedAt = (s: ApiSong) => {
    const override = overrides.get(s.id);
    return override !== undefined ? override : (s.likedAtUtc ?? null);
  };
  return songs.filter((s) => isTrackListSong(s, likedAt));
});
/** The Artists grid's default: built songs grouped by lead artist. */
const leadArtistGroups = $derived(buildArtistGroups(builtSongs, { primaryOnly: true }));
/** Built songs grouped by normalized multi-value genre. */
const genreGroups = $derived(buildGenreGroups(builtSongs));
/** Built songs grouped by release decade (plus Unknown). */
const decadeGroups = $derived(buildDecadeGroups(builtSongs));
/**
 * Songs per enrichment status, in one pass. The Inbox counts read it from every nav surface (tab
 * bar, sidebar, hubs, Pipeline); each used to filter the whole library per read.
 */
const enrichmentStatusCounts = $derived.by(() => {
  const counts: Record<NormalizedEnrichmentStatus, number> = {
    pending: 0,
    complete: 0,
    needsreview: 0,
    failed: 0
  };
  // Not the rows shared with you: only their owner can review or retry those.
  for (const s of songs) {
    if (!s.sharedByUserId) counts[mapEnrichmentStatus(s.enrichmentStatus)] += 1;
  }
  return counts;
});
/** Count of server-liked tracks in `trackListSongs` (recomputes only when `trackListSongs` changes). */
const baseFavouritesCount = $derived.by(() => {
  let count = 0;
  for (const s of trackListSongs) {
    if (s.likedAtUtc) count += 1;
  }
  return count;
});
/**
 * Effective favourites count in `trackListSongs`, layering `likeOverrides` in O(|likeOverrides|)
 * so tapping a heart on a 10,000-song library never scans the whole list.
 */
const favouritesCount = $derived.by(() => {
  const overrides = likeOverrides;
  let count = baseFavouritesCount;
  if (overrides.size === 0) return count;
  const likedAt = (s: ApiSong) => {
    const override = overrides.get(s.id);
    return override !== undefined ? override : (s.likedAtUtc ?? null);
  };
  for (const [id, override] of overrides) {
    const song = songsById.get(id);
    if (!song || !isTrackListSong(song, likedAt)) continue;
    const wasLiked = Boolean(song.likedAtUtc);
    const isLiked = Boolean(override);
    if (!wasLiked && isLiked) count += 1;
    else if (wasLiked && !isLiked) count -= 1;
  }
  return count;
});
/**
 * The Listen pages' sizes as their own pages count them — the Tracks list, the Albums grid and the
 * Artists grid — or null before the library has loaded. The sidebar's badges read this, so a badge
 * cannot promise a number its page does not list.
 */
const libraryCounts = $derived(
  songs.length === 0
    ? null
    : {
        tracks: trackListSongs.length,
        favourites: favouritesCount,
        albums: albums.length,
        artists: leadArtistGroups.length
      }
);

let viewHolds = 0;
let releaseViews: (() => void) | null = null;

function retainViews(): () => void {
  if (viewHolds++ === 0) {
    releaseViews = $effect.root(() => {
      $effect(() => {
        void songsById;
        void albums;
        void builtSongs;
        void trackListSongs;
        void leadArtistGroups;
        void enrichmentStatusCounts;
        void libraryCounts;
      });
    });
  }
  let released = false;
  return () => {
    if (released) return;
    released = true;
    if (--viewHolds === 0) {
      releaseViews?.();
      releaseViews = null;
    }
  };
}

// Whether the rows on screen come from more than one library: two grantors, or a grant beside the
// account's own music (an admin someone shared with). Only then does a per-row "shared" mark tell
// a row apart; with one source the list subtitle's "Shared by X" already says it for every row.
const mixedSources = $derived(
  grantors.length > 1 || (grantors.length > 0 && songs.some((s) => !s.sharedByUserId))
);

export const songsStore = {
  get snapshot() {
    return { songs, albums: albumDtos, details: detailAlbumDtos, grantors, likeOverrides };
  },
  /** Structural catalog state without local like overrides. */
  get catalogSnapshot() {
    return { songs, albums: albumDtos, details: detailAlbumDtos, grantors };
  },
  /** Monotonic revision incremented only after a like toggle is confirmed by the server. */
  get confirmedLikesRevision() {
    return confirmedLikesRevision;
  },
  restoreOffline(data: {
    songs: ApiSong[];
    albums: AlbumSummaryDto[];
    details: AlbumSummaryDto[];
    grantors: Grantor[];
  }) {
    reset();
    songs = data.songs;
    albumDtos = data.albums;
    detailAlbumDtos = data.details.length ? data.details : data.albums;
    grantors = data.grantors;
    detailAlbumsRequested = true;
    detailAlbumsState = 'loaded';
    loadedSignal = hasLoaded = true;
    loadedAt = Date.now();
  },
  get songs() {
    return songs;
  },
  /**
   * The store's rows by id — the objects themselves, so anything joining against them keeps seeing
   * an optimistic like. Use with {@link hydrateAlbums}. A play is not on the row: see
   * {@link playStatsOf}.
   */
  get songsById() {
    return songsById;
  },
  /** Changes whenever a counted play is shown; for a reader that only needs to know to look again. */
  get playsShown() {
    return playStats;
  },
  /** Changes whenever a local like override is applied or cleared; for O(|likeOverrides|) overlays. */
  get likeOverrides() {
    return likeOverrides;
  },
  /** Changes whenever a local rating override is applied or cleared. */
  get ratingOverrides() {
    return ratingOverrides;
  },
  /** The library's album cards: built songs only, folder-split albums folded together. */
  get albums() {
    return albums;
  },
  /** Built songs only — see the shared cuts above. */
  get builtSongs() {
    return builtSongs;
  },
  /** The Tracks list's base, which the Overview's Library rows count too. */
  get trackListSongs() {
    return trackListSongs;
  },
  /** Built songs by lead artist: the Artists grid's default grouping and the Overview's count. */
  get leadArtistGroups() {
    return leadArtistGroups;
  },
  /** Built songs by normalized genre: powers the Your Library Genres pill and album filter menu. */
  get genreGroups() {
    return genreGroups;
  },
  /** Built songs by release decade: powers the Your Library Decades pill and album filter menu. */
  get decadeGroups() {
    return decadeGroups;
  },
  /** Songs per normalized enrichment status (one pass); the Inbox counts' source. */
  get enrichmentStatusCounts() {
    return enrichmentStatusCounts;
  },
  /** Tracks / albums / artists as their pages count them; null until the library has loaded. */
  get libraryCounts() {
    return libraryCounts;
  },
  /**
   * Keep the shared cuts computed while the caller lives, so a page visit reuses them instead of
   * re-reading every row. Returns the release; the app shell holds one for the whole session.
   */
  retainViews,
  /**
   * Cards for the song-detail panel — every song including unbuilt ones, one card per destination
   * folder. Empty until {@link ensureDetailAlbums} has been called.
   */
  get detailAlbums() {
    return detailAlbums;
  },
  /**
   * Start loading the detail panel's cards. Only that panel needs them, so nothing else pays for
   * them; called when the panel opens rather than from the getter, because a read that quietly
   * starts a fetch is a side effect inside whatever `$derived` happens to touch it.
   */
  ensureDetailAlbums(): Promise<void> {
    if (detailAlbumsRequested) return detailAlbumsPromise ?? Promise.resolve();
    detailAlbumsRequested = true;
    return loadDetailAlbums();
  },
  /** {@link DetailAlbumsState}: whether an unresolved song means "missing" or "not loaded yet". */
  get detailAlbumsState() {
    return detailAlbumsState;
  },
  /** Fetch the detail cards again now — the panel's Retry after a failed first load. */
  reloadDetailAlbums(): Promise<void> {
    detailAlbumsRequested = true;
    return loadDetailAlbums();
  },
  get grantors() {
    return grantors;
  },
  /** More than one library is in the list — see `mixedSources` above. */
  get hasMixedSources() {
    return mixedSources;
  },
  /** The grantor of one song, or null when this account owns it. */
  grantorOf(song: Pick<ApiSong, 'sharedByUserId'>): Grantor | null {
    if (!song.sharedByUserId) return null;
    return grantors.find((g) => g.userId === song.sharedByUserId) ?? null;
  },
  get isLoading() {
    return isLoading;
  },
  /** True once a load has landed, so the rows are the library rather than "not asked yet". */
  get hasLoaded() {
    return hasLoaded;
  },
  /** {@link hasLoaded}, reactive: for a page that shows placeholders until the library is in. */
  get loaded() {
    return loadedSignal;
  },
  get error() {
    return error;
  },
  loadSongs,
  revalidate,
  applySongPatch,
  refreshAlbums,
  ensureLoaded,
  startLive,
  stopLive,
  toggleLike,
  likedAtOf,
  setRating,
  ratingOf,
  notePlayed,
  playStatsOf,
  reset
};

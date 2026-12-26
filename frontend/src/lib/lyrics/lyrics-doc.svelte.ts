import type {
  ApiError as ApiErrorClass,
  RecheckLyricsResponse,
  TrackLyricsResponse,
  VerifyLyricsTimingResponse
} from '#lib/api-client.ts';
import { isRefusal } from '#lib/refusal.ts';
import { lyricsSourceLabel, parseLyricsOrigin, type LyricsOrigin } from '#lib/lyrics-source.ts';
import type { LyricsProvenance, LyricsStatus, LyricsSyncStatus } from '#lib/types.ts';

/**
 * The server calls this module makes, injectable so the rules are unit-testable without a
 * network. Production callers omit it and get the real api-client functions.
 */
export type LyricsDocApi = {
  fetchTrackLyrics: (trackId: number) => Promise<TrackLyricsResponse>;
  recheckSongLyrics: (songId: number) => Promise<RecheckLyricsResponse>;
  verifyLyricsTiming: (songId: number) => Promise<VerifyLyricsTimingResponse>;
  /** The last fetched answer for a track, shown while a fresh fetch replaces it. */
  lastFetchedTrackLyrics?: (trackId: number) => TrackLyricsResponse | undefined;
  /** Real api-client error helpers, attached lazily so share routes keep api-client out of their static graph. */
  ApiError?: typeof ApiErrorClass;
  isPermissionError?: (err: unknown) => boolean;
};

export type RecheckLyricsOutcome =
  | { status: 'updated' }
  | { status: 'unchanged' }
  | { status: 'skipped' }
  | { status: 'error'; message: string; retryable: boolean };

const PERMISSION_CODES = new Set([
  'demo_read_only',
  'member_write_denied',
  'capability_required',
  'admin_required'
]);

const GENERIC_RECHECK_ERROR = 'Could not search for lyrics right now.';
const RELOAD_RECHECK_ERROR = 'Lyrics were found, but they could not be loaded right now.';

type ApiErrorLike = Error & { status: number; code: string | null };

function asApiError(err: unknown, api: LyricsDocApi | null): ApiErrorLike | null {
  if (api?.ApiError) {
    return err instanceof api.ApiError ? err : null;
  }
  if (
    err instanceof Error &&
    err.name === 'ApiError' &&
    typeof (err as { status?: unknown }).status === 'number'
  ) {
    return err as ApiErrorLike;
  }
  return null;
}

function checkPermissionError(err: unknown, api: LyricsDocApi | null): boolean {
  if (api?.isPermissionError) return api.isPermissionError(err);
  const apiErr = asApiError(err, api);
  if (!apiErr) return false;
  return apiErr.status === 403 || (apiErr.code != null && PERMISSION_CODES.has(apiErr.code));
}

function classifyRecheckError(
  err: unknown,
  api: LyricsDocApi | null,
  updatedOnServer: boolean
): { message: string; retryable: boolean } {
  const apiErr = asApiError(err, api);
  if (checkPermissionError(err, api)) {
    const message = apiErr?.message.trim() || 'You do not have permission to search for lyrics.';
    return { message, retryable: false };
  }
  if (updatedOnServer) {
    return { message: RELOAD_RECHECK_ERROR, retryable: true };
  }
  if (apiErr && (apiErr.status === 404 || apiErr.status === 422)) {
    const fallback =
      apiErr.status === 404
        ? 'This track could not be found.'
        : 'This track is not eligible for a lyrics search.';
    return { message: apiErr.message.trim() || fallback, retryable: false };
  }
  return { message: GENERIC_RECHECK_ERROR, retryable: true };
}

let cachedRealApi: LyricsDocApi | null = null;
let realApiPromise: Promise<LyricsDocApi> | null = null;

function loadRealApi(): Promise<LyricsDocApi> {
  if (cachedRealApi) return Promise.resolve(cachedRealApi);
  realApiPromise ??= import('#lib/api-client.ts').then(
    (mod) => {
      cachedRealApi = {
        ApiError: mod.ApiError,
        fetchTrackLyrics: mod.fetchTrackLyrics,
        isPermissionError: mod.isPermissionError,
        lastFetchedTrackLyrics: mod.lastFetchedTrackLyrics,
        recheckSongLyrics: mod.recheckSongLyrics,
        verifyLyricsTiming: mod.verifyLyricsTiming
      };
      return cachedRealApi;
    },
    (err: unknown) => {
      // Forgotten, or "Try again" would get this same failure back until a reload.
      realApiPromise = null;
      throw err;
    }
  );
  return realApiPromise;
}

export type LyricsDoc = ReturnType<typeof createLyricsDoc>;

/**
 * Where a song's fresh lyrics answer is: `loading`, `done` (it landed), `refused` (gone, or no
 * longer ours to read) or `failed` (a failure that asking again may fix).
 */
export type LyricsLoad = 'loading' | 'done' | 'refused' | 'failed';

/** A song's lyrics answer that someone else loads, for a document to show instead of fetching. */
export type LyricsAnswerSource = {
  /** The answer as it came: the fresh one, or a remembered one until that lands; null before either. */
  answer: () => TrackLyricsResponse | null;
  load: () => LyricsLoad;
  /** Asks again after a failure. */
  retry: () => void;
};

/**
 * One lyrics document on screen: its text (as passed in, or fetched when only the flags are
 * known), the Synced/Plain choice, and the two maintenance actions on the stored LRCLIB copy —
 * "Search for lyrics again" and "Check the timing" — with their results.
 *
 * This used to be LyricsPanel's own state. It moved out so Now Playing can offer those actions
 * from its ⋯ menu and show the timing verdict in the lyrics status row while no panel is mounted
 * (the artwork view), and so a remounted panel (a view change re-keys it) keeps what was loaded.
 * A panel that is handed no document still makes its own from its props — the share page and the
 * compare columns work exactly as before.
 *
 * Component-free like `createAiLyrics`: the owner's `$effect`s call `syncToSong()` and
 * `ensureLoaded()`; everything else is getters and actions.
 */
export function createLyricsDoc(opts: {
  songId: () => number | null;
  /**
   * Resets the document when it changes. Defaults to the song id; a document whose text can be
   * swapped wholesale for the same song (a fresh AI transcription) adds that to the key.
   */
  key?: () => string;
  synced: () => string | undefined;
  plain: () => string | undefined;
  hasSynced: () => boolean | undefined;
  hasPlain: () => boolean | undefined;
  status: () => LyricsStatus | undefined;
  provenance?: () => LyricsProvenance | null | undefined;
  /**
   * The caller computes provenance for exactly this document (Now Playing's LRCLIB and AI
   * documents), so it wins over the server's song-level value in the lyrics response — that one
   * describes whatever the player's default source is, which is the other document half the time.
   * A timing check's own verdict still wins over both.
   */
  trustProvidedProvenance?: boolean;
  /**
   * False for a document that is only ever what it was handed (an AI transcription): it must not
   * fetch, because the lyrics endpoint returns the LRCLIB text, not this document's.
   */
  fetchable?: boolean;
  /**
   * Someone else owns this song's lyrics answer (Now Playing's AI state, which asks the same
   * endpoint): the document shows it instead of fetching its own, so the two can never disagree or
   * race, and Retry asks the source. A re-check or timing check that writes newer lyrics takes over
   * from it until the key changes.
   */
  source?: LyricsAnswerSource;
  api?: LyricsDocApi;
}) {
  const injectedApi = opts.api;
  const resolveApi = (): Promise<LyricsDocApi> =>
    injectedApi ? Promise.resolve(injectedApi) : loadRealApi();
  const fetchable = opts.fetchable ?? true;
  const keyOf = () => (opts.key ? opts.key() : String(opts.songId()));

  let showSynced = $state(true);
  let loadedSynced = $state<string | null | undefined>(undefined);
  let loadedPlain = $state<string | null | undefined>(undefined);
  let loadState = $state<'idle' | 'loading' | 'error'>('idle');
  let loadedProvenance = $state<LyricsProvenance | null>(null);
  let verifiedProvenance = $state<LyricsProvenance | null>(null);
  let loadedSyncStatus = $state<LyricsSyncStatus | null>(null);
  let loadedSyncIssue = $state<string | null>(null);
  let loadedOrigin = $state<LyricsOrigin>('lrclib');
  let loadedGeniusSongId = $state<number | null>(null);
  // The lyrics sources keep gaining lyrics, so a track that had none (or only unsynced ones) when
  // it was enriched can have an LRC today. The background sweep picks that up on a multi-day
  // backoff; this is for when the user can already see the lyrics at a source. The server runs
  // the same provider fallback as enrichment (see recheckSongLyrics). The endpoint only ever
  // adds lyrics, so there is nothing to undo.
  let recheckState = $state<'idle' | 'checking' | 'unchanged' | 'error'>('idle');
  let recheckError = $state<string | null>(null);
  let recheckRetryable = $state(false);
  let statusOverride = $state<LyricsStatus | null>(null);
  // LRCLIB lyrics can belong to a different recording of the same song, in which case the words
  // are right and the timestamps are not. The endpoint runs the free checks first and only pays
  // for an AI listen when they cannot settle it.
  let verifyState = $state<'idle' | 'checking' | 'done'>('idle');
  let verifyMessage = $state<string | null>(null);
  // True while the document shows its source's answer, until an action writes newer lyrics.
  let following = $state(true);
  // Plain (non-reactive) guard so the owner's effect can't loop on its own reset.
  let syncedForKey: string | null = null;
  // Each of the document's own loads takes a ticket, so an older load for the same key (song 1, then
  // 2, then 1 again) never lands over a newer one. Plain, not $state.
  let loads = 0;
  let rechecks = 0;
  // Bumped when a re-check or a timing repair puts new text on screen, so a load already in flight
  // (older than that write) does not put the previous text back. Plain, not $state.
  let edits = 0;

  // What the document shows: its source's answer while it follows one, else what it loaded itself.
  const source = $derived(following ? opts.source : undefined);
  const sourced = $derived(source ? source.answer() : null);
  const shownSynced = $derived(
    source ? (sourced?.synced ?? undefined) : (loadedSynced ?? undefined)
  );
  const shownPlain = $derived(source ? (sourced?.plain ?? undefined) : (loadedPlain ?? undefined));
  const shownLoadState = $derived.by(() => {
    if (!source) return loadState;
    // A remembered answer with words covers both the load and a failure that asking again may fix.
    if (shownSynced || shownPlain) return 'idle';
    const load = source.load();
    return load === 'loading' ? 'loading' : load === 'done' ? 'idle' : 'error';
  });
  const shownMeta = $derived(
    source
      ? {
          origin: parseLyricsOrigin(sourced?.lyricsOrigin),
          geniusSongId: sourced?.geniusSongId ?? null,
          provenance: sourced?.lyricsProvenance ?? null,
          syncStatus: sourced?.lyricsSyncStatus ?? null,
          syncIssue: sourced?.lyricsSyncIssue ?? null
        }
      : {
          origin: loadedOrigin,
          geniusSongId: loadedGeniusSongId,
          provenance: loadedProvenance,
          syncStatus: loadedSyncStatus,
          syncIssue: loadedSyncIssue
        }
  );

  const hasSynced = $derived(Boolean(shownSynced) || Boolean(opts.hasSynced()));
  const hasPlain = $derived(Boolean(shownPlain) || Boolean(opts.hasPlain()));
  const hasAny = $derived(hasSynced || hasPlain);
  const effectiveStatus = $derived(statusOverride ?? opts.status());
  // The document's own fetch is the richer source (it carries the timing verdict too), so it wins
  // over the prop once it lands. Before that, the prop is what the caller already had.
  const effectiveProvenance = $derived(
    verifiedProvenance ??
      (opts.trustProvidedProvenance
        ? (opts.provenance?.() ?? shownMeta.provenance)
        : (shownMeta.provenance ?? opts.provenance?.())) ??
      null
  );

  function applyLyricsMeta(data: {
    lyricsProvenance?: LyricsProvenance | null;
    lyricsSyncStatus?: LyricsSyncStatus | null;
    lyricsSyncIssue?: string | null;
    lyricsOrigin?: string | null;
    geniusSongId?: number | null;
  }) {
    loadedOrigin = parseLyricsOrigin(data.lyricsOrigin);
    loadedGeniusSongId = data.geniusSongId ?? null;
    loadedProvenance = data.lyricsProvenance ?? null;
    loadedSyncStatus = data.lyricsSyncStatus ?? null;
    loadedSyncIssue = data.lyricsSyncIssue ?? null;
  }

  /** An action is about to write newer lyrics than the source's: keep a copy and stop following. */
  function detach() {
    if (!source) return;
    loadedSynced = sourced?.synced ?? undefined;
    loadedPlain = sourced?.plain ?? undefined;
    applyLyricsMeta(sourced ?? {});
    loadState = 'idle';
    following = false;
  }

  return {
    get showSynced() {
      return showSynced;
    },
    get synced() {
      return shownSynced;
    },
    get plain() {
      return shownPlain;
    },
    get loadState() {
      return shownLoadState;
    },
    get hasSynced() {
      return hasSynced;
    },
    get hasPlain() {
      return hasPlain;
    },
    get hasAny() {
      return hasAny;
    },
    get status() {
      return effectiveStatus;
    },
    get provenance() {
      return effectiveProvenance;
    },
    get syncStatus() {
      return shownMeta.syncStatus;
    },
    get syncIssue() {
      return shownMeta.syncIssue;
    },
    /** Which service the loaded lyrics came from; LRCLIB until the lyrics response says otherwise. */
    get origin() {
      return shownMeta.origin;
    },
    get geniusSongId() {
      return shownMeta.geniusSongId;
    },
    get sourceLabel() {
      return lyricsSourceLabel(shownMeta.origin);
    },
    get recheckState() {
      return recheckState;
    },
    get recheckError() {
      return recheckError;
    },
    get recheckRetryable() {
      return recheckRetryable;
    },
    get verifyState() {
      return verifyState;
    },
    get verifyMessage() {
      return verifyMessage;
    },
    /** Both a synced and a plain version are loaded, so the Synced / Plain choice means something. */
    get canToggleSynced() {
      return Boolean(shownSynced) && Boolean(shownPlain);
    },

    setShowSynced(value: boolean) {
      showSynced = value;
    },

    /**
     * Re-sync from the inputs when the key (normally the song) changes. The panel instance is reused
     * across tracks, so a one-time guard would freeze the first song's lyrics and the auto-fetch
     * would never re-fire. Keyed on the song — not on the lyric inputs — so an in-place fetch
     * result for the same song doesn't get clobbered by the props it replaced.
     */
    syncToSong() {
      const key = keyOf();
      if (syncedForKey === key) return;
      syncedForKey = key;
      following = true;
      loadedSynced = opts.synced();
      loadedPlain = opts.plain();
      loadedProvenance = null;
      verifiedProvenance = null;
      loadedSyncStatus = null;
      loadedSyncIssue = null;
      loadedOrigin = 'lrclib';
      loadedGeniusSongId = null;
      loadState = 'idle';
      recheckState = 'idle';
      recheckError = null;
      recheckRetryable = false;
      rechecks += 1;
      verifyState = 'idle';
      verifyMessage = null;
      statusOverride = null;
    },

    /** Fetch the text when the flags say lyrics exist but none were handed in (or sourced). */
    ensureLoaded() {
      const songId = opts.songId();
      if (opts.source || !fetchable || songId === null) return;
      if (!hasAny || loadedSynced || loadedPlain || loadState !== 'idle') return;
      const key = keyOf();
      const apply = (data: TrackLyricsResponse) => {
        loadedSynced = data.synced ?? undefined;
        loadedPlain = data.plain ?? undefined;
        applyLyricsMeta(data);
      };
      // A remembered answer stands in only when it has words to show; one without leaves the load
      // (and its failure, with a Retry) visible rather than a blank page.
      const syncApi = injectedApi ?? cachedRealApi;
      const remembered = syncApi?.lastFetchedTrackLyrics?.(songId);
      let last = remembered?.synced || remembered?.plain ? remembered : undefined;
      if (last) apply(last);
      else loadState = 'loading';
      const editsBefore = edits;
      const ticket = ++loads;
      // Dropped when the song changed, a check wrote newer lyrics, or a newer load started, while
      // it was in flight.
      const stillWanted = () => syncedForKey === key && edits === editsBefore && loads === ticket;
      const runFetch = (api: LyricsDocApi) => {
        if (!stillWanted()) return;
        if (!last) {
          const loadedRemembered = api.lastFetchedTrackLyrics?.(songId);
          if (loadedRemembered?.synced || loadedRemembered?.plain) {
            last = loadedRemembered;
            apply(last);
          }
        }
        void api
          .fetchTrackLyrics(songId)
          .then((data) => {
            if (!stillWanted()) return;
            apply(data);
            loadState = 'idle';
          })
          .catch((err: unknown) => {
            if (!stillWanted()) return;
            // A remembered answer covers a network blip, never a refusal (gone, or access revoked).
            if (last && !isRefusal(err)) return;
            loadedSynced = undefined;
            loadedPlain = undefined;
            // Nor does anything a remembered answer said about those lyrics (source, timing verdict).
            applyLyricsMeta({});
            loadState = 'error';
          });
      };
      if (syncApi) {
        runFetch(syncApi);
      } else {
        void loadRealApi()
          .then(runFetch)
          .catch(() => {
            if (!stillWanted()) return;
            if (last) return;
            loadedSynced = undefined;
            loadedPlain = undefined;
            applyLyricsMeta({});
            loadState = 'error';
          });
      }
    },

    /** After a failed load: the source asks again, or back to idle so `ensureLoaded` does. */
    retry() {
      if (source) source.retry();
      else if (loadState === 'error') loadState = 'idle';
    },

    async recheck(): Promise<RecheckLyricsOutcome> {
      const songId = opts.songId();
      if (songId === null || recheckState === 'checking') return { status: 'skipped' };
      const key = keyOf();
      const ticket = ++rechecks;
      recheckState = 'checking';
      recheckError = null;
      recheckRetryable = false;
      let api: LyricsDocApi | null = injectedApi ?? cachedRealApi;
      let updatedOnServer = false;
      try {
        api = await resolveApi();
        const result = await api.recheckSongLyrics(songId);
        if (syncedForKey !== key || rechecks !== ticket) return { status: 'skipped' };
        if (!result.updated) {
          recheckState = 'unchanged';
          return { status: 'unchanged' };
        }
        updatedOnServer = true;
        const lyrics = await api.fetchTrackLyrics(songId);
        if (syncedForKey !== key || rechecks !== ticket) return { status: 'skipped' };
        detach();
        edits += 1;
        loadState = 'idle';
        loadedSynced = lyrics.synced ?? undefined;
        loadedPlain = lyrics.plain ?? undefined;
        applyLyricsMeta(lyrics);
        statusOverride = result.lyricsStatus as LyricsStatus;
        recheckState = 'idle';
        return { status: 'updated' };
      } catch (err: unknown) {
        if (syncedForKey !== key || rechecks !== ticket) return { status: 'skipped' };
        const { message, retryable } = classifyRecheckError(err, api, updatedOnServer);
        recheckState = 'error';
        recheckError = message;
        recheckRetryable = retryable;
        return { status: 'error', message, retryable };
      }
    },

    async verifyTiming() {
      const songId = opts.songId();
      if (songId === null || verifyState === 'checking') return;
      const key = keyOf();
      verifyState = 'checking';
      verifyMessage = null;
      let repairedOnServer = false;
      try {
        const api = await resolveApi();
        const result = await api.verifyLyricsTiming(songId);
        if (syncedForKey !== key) return;
        detach();
        loadedSyncStatus = result.lyricsSyncStatus;
        loadedSyncIssue = result.lyricsSyncIssue ?? null;
        loadedProvenance = result.lyricsProvenance ?? loadedProvenance;
        verifiedProvenance = result.lyricsProvenance ?? null;

        if (result.repaired) {
          repairedOnServer = true;
          // Every timestamp moved, so the text on screen is stale — pull the repaired LRC.
          const lyrics = await api.fetchTrackLyrics(songId);
          if (syncedForKey !== key) return;
          edits += 1;
          loadState = 'idle';
          loadedSynced = lyrics.synced ?? undefined;
          loadedPlain = lyrics.plain ?? undefined;
          const shift = Math.round((result.lyricsSyncOffsetMs ?? 0) / 1000);
          verifyMessage = `Timing repaired — every line moved ${Math.abs(shift)}s ${shift >= 0 ? 'later' : 'earlier'}.`;
        } else if (result.deferred) {
          // Nothing was learned and nothing was spent: the transcription quota is busy. Say that
          // rather than letting the free checks' verdict read as the final answer.
          verifyMessage = 'The AI check is rate-limited right now — try again in a minute.';
        } else if (result.lyricsSyncStatus === 'Ok') {
          verifyMessage = 'The timing matches the audio.';
        } else if (result.lyricsSyncStatus === 'Plausible') {
          // Only the free checks ran: they can't hear an LRC that is a few seconds out.
          verifyMessage = 'Nothing looks wrong, but the AI could not listen to check it.';
        } else if (result.lyricsSyncStatus === 'Unverifiable') {
          verifyMessage = 'Could not tell — try a full AI re-sync instead.';
        }
        verifyState = 'done';
      } catch {
        if (syncedForKey !== key) return;
        verifyMessage = repairedOnServer
          ? 'The timing was repaired, but the new lyrics could not be loaded right now.'
          : 'The timing check could not be completed.';
        verifyState = 'done';
      }
    }
  };
}

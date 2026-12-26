import {
  fetchTrackLyrics,
  lastFetchedTrackLyrics,
  setPreferredLyricsSource,
  transcribeSongLyrics,
  translateSongLyrics,
  type ApiSong,
  type TrackLyricsResponse,
  type TranscribeLyricsResponse,
  type TranslateLyricsResponse
} from '#lib/api-client.ts';
import { isRefusal } from '#lib/refusal.ts';
import { toast } from 'svelte-sonner';
import { computeLyricsProvenance } from '#lib/lyrics/provenance.ts';
import { isConfirmedInstrumental } from '#lib/lyrics/instrumental.ts';
import type { LyricsProvenance, LyricsStatus } from '#lib/types.ts';
import type { LyricsLoad } from '#lib/lyrics/lyrics-doc.svelte.ts';

export type LyricsSource = 'lrclib' | 'transcribed';
export type LyricsViewMode = 'original' | 'pronunciation' | 'translation';
export type EnhanceState = 'idle' | 'transcribing' | 'translating' | 'success' | 'error';

/** An already-English song completes with a language code but no generated documents. */
function isAlreadyEnglish(t: AiTranslation): boolean {
  return (
    t.language === 'en' &&
    !t.romanizedSynced &&
    !t.romanizedPlain &&
    !t.translatedSynced &&
    !t.translatedPlain
  );
}

export type AiTranscription = {
  synced?: string;
  plain?: string;
  model?: string;
  at?: string;
  /**
   * True when the transcription re-timed the song's OWN official lyrics rather than inventing its
   * words — the bit that separates an "AI Enhanced" label from an "AI Generated" one.
   */
  alignedToReference?: boolean;
};

/** Pronunciation (romanization) + English translation — display-only documents. */
export type AiTranslation = {
  romanizedSynced?: string;
  romanizedPlain?: string;
  translatedSynced?: string;
  translatedPlain?: string;
  language?: string;
  model?: string;
  at?: string;
};

/** The lyrics document the big synced viewer should show — AI or LRCLIB, resolved in one place. */
export type ViewerLyricsDoc = {
  synced: string | undefined;
  plain: string | undefined;
  status: LyricsStatus;
  hasSynced: boolean;
  hasPlain: boolean;
};

/**
 * The server calls this module makes, injectable so the state machine is unit-testable
 * without a network. Production callers omit it and get the real api-client functions.
 */
export type AiLyricsApi = {
  fetchTrackLyrics: (trackId: number) => Promise<TrackLyricsResponse>;
  /** The last fetched answer for a track, shown while a fresh fetch replaces it. */
  lastFetchedTrackLyrics?: (trackId: number) => TrackLyricsResponse | undefined;
  transcribeSongLyrics: (songId: number) => Promise<TranscribeLyricsResponse>;
  translateSongLyrics: (songId: number) => Promise<TranslateLyricsResponse>;
  setPreferredLyricsSource: (
    songId: number,
    source: LyricsSource
  ) => Promise<{
    id: number;
    preferredLyricsSource: string;
    lyricsTranslationStale?: boolean | null;
  }>;
};

const realApi: AiLyricsApi = {
  fetchTrackLyrics,
  lastFetchedTrackLyrics,
  transcribeSongLyrics,
  translateSongLyrics,
  setPreferredLyricsSource
};

export type AiLyrics = ReturnType<typeof createAiLyrics>;

/**
 * The song and its lyric flags as the library row gives them. A change means the server's lyrics may
 * have changed (or are no longer ours to read), so everything showing them fetches again. Now Playing's
 * LRCLIB document keys on the same value as the AI state, so a refresh one sees, the other sees too.
 */
export function lyricsFetchKey(song: ApiSong): string {
  return [
    song.id,
    song.hasTranscribedLyrics === true,
    song.hasSyncedLyrics === true,
    song.hasPlainLyrics === true,
    song.preferredLyricsSource ?? '',
    song.lyricsStatus ?? ''
  ].join(':');
}

/** What the AI state knows about one song. `songId` is null before the first song is synced. */
type SongState = {
  songId: number | null;
  /**
   * Where the song's own fresh lyrics answer is: `loading`, `done` (it landed), `refused` (gone, or
   * no longer ours to read) or `failed` (a failure that asking again may fix; `retry()` asks again).
   */
  load: LyricsLoad;
  /** The song's lyrics answer as it came: the fresh one, or a remembered one until that lands. */
  answer: TrackLyricsResponse | null;
  /**
   * What the song's own lyrics response said: its status, and the words it carries (the official
   * lyrics for the owner, the displayed ones for a guest, whose answer names no status). It is
   * fresher than the library row, which the background AI sync and the lyrics re-check can outdate,
   * so it wins once it lands.
   */
  fetched: {
    status: LyricsStatus | null;
    hasLyrics: boolean;
    synced: string | undefined;
    plain: string | undefined;
    isInstrumental: boolean | undefined;
  } | null;
  transcription: AiTranscription | null;
  /** Non-null when the stored LRC's timestamps were repaired by a measured offset. */
  syncOffsetMs: number | null;
  /** Which version the big synced viewer shows when both exist. */
  preferredSource: LyricsSource;
  showCompare: boolean;
  preferSaving: boolean;
  translation: AiTranslation | null;
  lyricsView: LyricsViewMode;
  /**
   * True when the stored translation was generated from lyrics that have since changed. Actions
   * that change the display lyrics (a preferred-source flip) regenerate it.
   */
  translationStale: boolean;
  /** Progress of the combined "Enhance with AI" run: the stage in flight, then the outcome banner. */
  enhanceState: EnhanceState;
  enhanceStep: number | null;
  enhanceTotalSteps: number | null;
  enhanceError: string | null;
};

/** A song's state before anything about it has been fetched: only its library row is known. */
function freshState(song: ApiSong | null): SongState {
  return {
    songId: song?.id ?? null,
    load: 'loading',
    answer: null,
    fetched: null,
    transcription: null,
    syncOffsetMs: null,
    preferredSource: song?.preferredLyricsSource === 'Transcribed' ? 'transcribed' : 'lrclib',
    showCompare: false,
    preferSaving: false,
    translation: null,
    lyricsView: 'original',
    translationStale: false,
    enhanceState: 'idle',
    enhanceStep: null,
    enhanceTotalSteps: null,
    enhanceError: null
  };
}

/**
 * The AI-lyrics subsystem of the track panel: the "Enhance with AI" two-stage run
 * (transcribe/re-sync, then pronunciation + translation), which lyrics document the
 * viewer shows, the LRCLIB-vs-AI player default, and the staleness rule that keeps a
 * generated translation aligned with whatever lyrics are on screen.
 *
 * This used to live inline in TrackPanel.svelte, where none of it was reachable from a
 * test. Like `createTrackListView`, it is deliberately component-free: the caller owns
 * the `$effect` that drives `syncToSong()` on song changes, and rendering reads the
 * getters — so the whole decision surface runs under vitest with a stubbed API.
 */
export function createAiLyrics(opts: {
  song: () => ApiSong;
  /** Enhance/prefer are server writes on the owner's rows; friends only view existing documents. */
  isOwner: () => boolean;
  /** True when a transcription provider is configured server-side. */
  lyricsFeatureEnabled: () => boolean;
  /** True when a translation provider is configured server-side. */
  translationFeatureEnabled: () => boolean;
  api?: AiLyricsApi;
}) {
  const api = opts.api ?? realApi;

  const song = $derived(opts.song());
  const isOwner = $derived(opts.isOwner());
  const lyricsFeatureEnabled = $derived(opts.lyricsFeatureEnabled());
  const translationFeatureEnabled = $derived(opts.translationFeatureEnabled());

  // Plain (non-reactive) guards so re-syncing on song change can't loop the caller's effect.
  let loadedForSongId: number | null = null;
  // The song and its lyric flags as last fetched for: a library refresh that changes the flags (the
  // background AI sync gave the song lyrics) fetches again without resetting what is on screen.
  let fetchedForKey: string | null = null;
  // Bumped by every write of the AI lyrics from an action, so a load that was already in flight
  // (older than that write) does not put the previous state back. Plain, not $state.
  let edits = 0;
  let enhanceTimer: ReturnType<typeof setTimeout> | null = null;

  // Everything known about one song lives in one object that names the song, and `syncToSong()`
  // starts a fresh one when the song changes. `song` moves before that runs, and effects that run in
  // between (a child LyricsPanel's, which Svelte runs before its owner's) copy what the getters say
  // into the new song's documents. So the getters read `shown`, which is the clean state of the song
  // on screen until its own state exists — never the previous song's.
  let own = $state<SongState>(freshState(null));
  const shown = $derived(own.songId === song.id ? own : freshState(song));
  const fetched = $derived(shown.fetched);
  const enhanceBusy = $derived(
    shown.enhanceState === 'transcribing' || shown.enhanceState === 'translating'
  );

  /** Clears the success/error banner after a beat; cancels any pending reset first. */
  function settleEnhance(ms: number) {
    if (enhanceTimer) clearTimeout(enhanceTimer);
    enhanceTimer = setTimeout(() => {
      enhanceTimer = null;
      own.enhanceState = 'idle';
      own.enhanceStep = null;
      own.enhanceTotalSteps = null;
      own.enhanceError = null;
    }, ms);
  }

  const lyricsStatus = $derived(
    (fetched?.status ?? song.lyricsStatus ?? 'NotFetched') as LyricsStatus
  );
  const hasLyrics = $derived(
    fetched
      ? fetched.hasLyrics
      : Boolean(song.hasSyncedLyrics) || Boolean(song.hasPlainLyrics) || lyricsStatus === 'Fetched'
  );
  const confirmedInstrumental = $derived(
    fetched?.status ? fetched.status === 'Instrumental' : isConfirmedInstrumental(song)
  );

  const translationIsEnglish = $derived(
    shown.translation != null && isAlreadyEnglish(shown.translation)
  );
  const hasTranslation = $derived(shown.translation != null && !translationIsEnglish);

  // What the single AI action can actually do for this track. Translation needs lyrics to work from,
  // which stage 1 may itself have just produced — hence the `transcription` term, read fresh between
  // the two stages (a demo row with no file on disk fails stage 1 and falls through to stage 2).
  // Owner-gated: these are server writes on the owner's rows; friends still SEE existing
  // pronunciation/translation documents (hasTranslation), they just can't generate them.
  const canTranscribe = $derived(isOwner && lyricsFeatureEnabled && !confirmedInstrumental);
  const canTranslate = $derived(
    isOwner &&
      translationFeatureEnabled &&
      !confirmedInstrumental &&
      (hasLyrics || shown.transcription != null)
  );
  const canEnhance = $derived(canTranscribe || canTranslate);
  const hasAiOutput = $derived(shown.transcription != null || shown.translation != null);

  // The button says what this particular track will get, since either half can be unconfigured.
  const enhanceLabel = $derived.by(() => {
    if (!canTranslate) return hasAiOutput ? 'Re-sync with AI' : 'Transcribe with AI';
    if (!canTranscribe) return hasAiOutput ? 'Regenerate' : 'Pronunciation & translation';
    if (hasAiOutput) return 'Redo with AI';
    return hasLyrics ? 'Improve with AI' : 'Generate with AI';
  });

  // Comparison only makes sense once an AI transcription exists alongside LRCLIB lyrics.
  const canCompare = $derived(lyricsFeatureEnabled && shown.transcription != null && hasLyrics);
  const comparing = $derived(shown.showCompare && canCompare);
  // The big synced viewer shows the AI version when it's the chosen default (or it's all we have).
  const showAiInViewer = $derived(
    lyricsFeatureEnabled &&
      shown.transcription != null &&
      (!hasLyrics || shown.preferredSource === 'transcribed')
  );

  // Secondary document stacked under the original lines, picked by the current lyrics view. The
  // translation was generated from the *display* lyrics, so it isn't offered inside the compare
  // split, and a STALE document (generated from since-changed lyrics) is never stacked — its lines
  // would misalign with what's on screen.
  const secondarySynced = $derived.by(() => {
    if (comparing || !hasTranslation || shown.translationStale) return undefined;
    if (shown.lyricsView === 'pronunciation') return shown.translation?.romanizedSynced;
    if (shown.lyricsView === 'translation') return shown.translation?.translatedSynced;
    return undefined;
  });
  const secondaryPlain = $derived.by(() => {
    if (comparing || !hasTranslation || shown.translationStale) return undefined;
    if (shown.lyricsView === 'pronunciation') return shown.translation?.romanizedPlain;
    if (shown.lyricsView === 'translation') return shown.translation?.translatedPlain;
    return undefined;
  });

  // What was fetched, where it was: the library row can be older than the lyrics on screen.
  const hasSynced = $derived(fetched ? Boolean(fetched.synced) : song.hasSyncedLyrics === true);

  // The AI disclosure for whatever the viewer is showing right now. Recomputed locally because the
  // compare toggle switches sources without a refetch, so the server's value would go stale the
  // moment the user flips it.
  const viewerProvenance = $derived(
    computeLyricsProvenance({
      showingTranscription: showAiInViewer,
      alignedToReference: shown.transcription?.alignedToReference === true,
      hasSyncedLyrics: hasSynced,
      syncOffsetMs: shown.syncOffsetMs
    })
  );

  // The compare view shows both versions at once, so each column states its own provenance rather
  // than the viewer default's.
  const lrclibProvenance = $derived<LyricsProvenance>(
    computeLyricsProvenance({
      showingTranscription: false,
      alignedToReference: false,
      hasSyncedLyrics: hasSynced,
      syncOffsetMs: shown.syncOffsetMs
    })
  );
  const aiProvenance = $derived(
    computeLyricsProvenance({
      showingTranscription: true,
      alignedToReference: shown.transcription?.alignedToReference === true,
      hasSyncedLyrics: hasSynced,
      syncOffsetMs: shown.syncOffsetMs
    })
  );

  // The mobile lyrics card / fullscreen overlay present the same source as the big viewer.
  const expandable = $derived(
    !confirmedInstrumental &&
      (showAiInViewer
        ? Boolean(shown.transcription?.synced || shown.transcription?.plain)
        : hasLyrics)
  );

  // Every LyricsPanel showing "the viewer's lyrics" (mobile card, desktop theater, fullscreen
  // overlay) renders this one resolved document instead of re-deciding AI-vs-LRCLIB inline.
  const viewerDoc = $derived.by<ViewerLyricsDoc>(() => {
    if (showAiInViewer) {
      return {
        synced: shown.transcription?.synced,
        plain: shown.transcription?.plain,
        status: 'Fetched',
        hasSynced: Boolean(shown.transcription?.synced),
        hasPlain: Boolean(shown.transcription?.plain)
      };
    }
    return {
      synced: song.syncedLyrics ?? undefined,
      plain: song.plainLyrics ?? undefined,
      status: lyricsStatus,
      hasSynced: song.hasSyncedLyrics ?? false,
      hasPlain: song.hasPlainLyrics ?? false
    };
  });
  // {#key} value for those panels: remounts when the shown source (or a fresh transcription's
  // timestamp) changes. Switching the stacked view (original / pronunciation / translation) updates
  // LyricsPanel in place so manual scroll position and follow-mode state are preserved.
  const viewerKey = $derived(showAiInViewer ? `ai-${shown.transcription?.at}` : 'lrclib');

  /**
   * Whether an action's state is still the one on screen. A run belongs to the state it started on:
   * the prop can move before `syncToSong` has run, and coming back to a song starts its state afresh.
   */
  function live(state: SongState): boolean {
    return own === state && song.id === state.songId;
  }

  // "Enhance with AI" runs the transcription (which re-times the song's own official lyrics when it
  // has them, so it doubles as a re-sync) and then the pronunciation + translation, in one click.
  // The two server calls stay separate so the first result lands on screen while the second runs.

  /** Stage 1 — transcribe/re-sync the audio and reflect the server's (possibly promoted) default. */
  async function runTranscribe(state: SongState, id: number) {
    const r = await api.transcribeSongLyrics(id);
    if (!wroteFor(state, id)) return; // another song, or a newer visit to this one, is on screen
    edits += 1;
    state.transcription = {
      synced: r.lineTimedSynced ?? r.synced ?? undefined,
      plain: r.plain ?? undefined,
      model: r.model ?? undefined,
      at: r.transcribedAtUtc ?? undefined,
      alignedToReference: r.resynced === true
    };
    // A re-sync of the song's own official lyrics is promoted server-side; mirror that here so the
    // viewer shows the freshly-timed version straight away.
    if (r.preferredLyricsSource) {
      state.preferredSource = r.preferredLyricsSource === 'Transcribed' ? 'transcribed' : 'lrclib';
    }
    // The new lyrics may have replaced the text an existing pronunciation/translation was generated
    // from. Stage 2 regenerates it either way; this just keeps the mismatched doc off screen.
    if (state.translation != null) state.translationStale = r.lyricsTranslationStale === true;
  }

  /** Stage 2 — pronunciation + English translation of whatever stage 1 left on screen. */
  async function runTranslate(state: SongState, id: number) {
    const r = await api.translateSongLyrics(id);
    if (!wroteFor(state, id)) return;
    edits += 1;
    const translation: AiTranslation = {
      romanizedSynced: r.romanizedSynced ?? undefined,
      romanizedPlain: r.romanizedPlain ?? undefined,
      translatedSynced: r.translatedSynced ?? undefined,
      translatedPlain: r.translatedPlain ?? undefined,
      language: r.detectedLanguage ?? undefined,
      model: r.model ?? undefined,
      at: r.lyricsTranslatedAtUtc ?? undefined
    };
    state.translation = translation;
    if (state.lyricsView === 'original' && (r.romanizedSynced || r.romanizedPlain)) {
      state.lyricsView = 'pronunciation'; // show the fresh result right away
    }
    state.translationStale = false;
    // Nothing to show for an English song, so the answer is a passing note, not a status line.
    if (isAlreadyEnglish(translation)) toast('Lyrics are already in English.');
  }

  // Sets every field from the answer, so a fresh fetch also clears what a remembered one had.
  function apply(state: SongState, d: TrackLyricsResponse) {
    state.answer = d;
    state.fetched = {
      status: (d.lyricsStatus as LyricsStatus | undefined) ?? null,
      hasLyrics: Boolean(d.synced) || Boolean(d.plain) || d.lyricsStatus === 'Fetched',
      synced: d.synced ?? undefined,
      plain: d.plain ?? undefined,
      isInstrumental: d.isInstrumental ?? undefined
    };
    // LRCLIB's instrumental verdict outranks a transcript made before it, which the server keeps.
    state.transcription =
      d.lyricsStatus !== 'Instrumental' && (d.transcribedSynced || d.transcribedPlain)
        ? {
            // Heard lines timed and the rest untimed beats every line interpolated, when the server has it.
            synced: d.lineTimedSynced ?? d.transcribedSynced ?? undefined,
            plain: d.transcribedPlain ?? undefined,
            model: d.transcriptionModel ?? undefined,
            at: d.transcribedAtUtc ?? undefined,
            alignedToReference: d.transcriptionAlignedToReference === true
          }
        : null;
    state.syncOffsetMs = d.lyricsSyncOffsetMs ?? null;
    // Nothing is shown for an instrumental, so neither is a translation of it.
    const translated =
      d.lyricsTranslationStatus === 'Completed' && d.lyricsStatus !== 'Instrumental';
    state.translation = translated
      ? {
          romanizedSynced: d.romanizedSynced ?? undefined,
          romanizedPlain: d.romanizedPlain ?? undefined,
          translatedSynced: d.translatedSynced ?? undefined,
          translatedPlain: d.translatedPlain ?? undefined,
          language: d.detectedLanguage ?? undefined,
          model: d.lyricsTranslationModel ?? undefined,
          at: d.lyricsTranslatedAtUtc ?? undefined
        }
      : null;
    state.translationStale = translated && d.lyricsTranslationStale === true;
    // The server may have promoted or demoted the AI version since the library was loaded. A flip the
    // listener is saving right now wins.
    if (d.preferredLyricsSource && !state.preferSaving)
      state.preferredSource = d.preferredLyricsSource === 'Transcribed' ? 'transcribed' : 'lrclib';
  }

  // Each load takes a ticket, so an older load for the same song (one a write evicted from the
  // request cache, then a flag change fetched again) never lands over a newer one. Plain, not $state.
  let loads = 0;

  /** Fetches song `id`'s lyrics into `state`, unless something newer overtakes the answer. */
  function load(state: SongState, id: number) {
    const ticket = ++loads;
    const editsBefore = edits;
    const newest = () => own === state && loads === ticket;
    // Dropped as well when an action wrote newer lyrics while it was in flight.
    const stillWanted = () => newest() && edits === editsBefore;
    state.load = 'loading';
    api
      .fetchTrackLyrics(id)
      .then((d) => {
        if (!newest()) return;
        state.load = 'done';
        if (stillWanted()) apply(state, d);
      })
      .catch((err: unknown) => {
        if (!newest()) return;
        // A failure that asking again may fix is no verdict on whether the song has lyrics, so the
        // song stays unsettled (and Now Playing stays where it is) rather than trusting a remembered
        // one, and Retry asks again.
        if (!isRefusal(err)) {
          state.load = 'failed';
          return;
        }
        state.load = 'refused';
        if (!stillWanted()) return;
        // Gone, or no longer ours to read: nothing a remembered answer said still stands.
        state.answer = null;
        state.fetched = null;
        state.transcription = null;
        state.syncOffsetMs = null;
        state.translation = null;
        state.translationStale = false;
      });
  }

  /**
   * After a write for song `id` succeeded: whether its state is still on screen to take the result.
   * When it is not, but `id` is on screen again with a newer state (left and came back), that state
   * fetches afresh, since its own load may predate the write.
   */
  function wroteFor(state: SongState, id: number): boolean {
    if (live(state)) return true;
    if (own.songId === id && song.id === id) load(own, id);
    return false;
  }
  return {
    get transcription() {
      return shown.transcription;
    },
    get translation() {
      return shown.translation;
    },
    get translationStale() {
      return shown.translationStale;
    },
    get syncOffsetMs() {
      return shown.syncOffsetMs;
    },
    get preferredSource() {
      return shown.preferredSource;
    },
    get lyricsView() {
      return shown.lyricsView;
    },
    get showCompare() {
      return shown.showCompare;
    },
    get preferSaving() {
      return shown.preferSaving;
    },
    get enhanceState() {
      return shown.enhanceState;
    },
    get enhanceStep() {
      return shown.enhanceStep;
    },
    get enhanceTotalSteps() {
      return shown.enhanceTotalSteps;
    },
    get enhanceError() {
      return shown.enhanceError;
    },
    get enhanceBusy() {
      return enhanceBusy;
    },
    /** LRCLIB calls the song instrumental, by the freshest answer the app has. */
    get confirmedInstrumental() {
      return confirmedInstrumental;
    },
    /** The song is marked instrumental, by LRCLIB or the AI, by the freshest answer the app has. */
    get isInstrumental() {
      return fetched?.isInstrumental ?? song.isInstrumental === true;
    },
    /**
     * This song's own fresh lyrics answer has arrived (or was refused), so `hasLyrics` is the
     * server's word. A remembered answer shown meanwhile does not count: it can be out of date.
     */
    get lyricsSettled() {
      return shown.load === 'done' || shown.load === 'refused';
    },
    /** Where the song's own fresh lyrics answer is (see `SongState.load`). */
    get lyricsLoad() {
      return shown.load;
    },
    /**
     * The song's lyrics answer as it came, for a document that shows it rather than fetching its
     * own: the fresh one, or a remembered one until that lands; null before either, or once refused.
     */
    get lyricsAnswer() {
      return shown.answer;
    },
    /**
     * The words the song's own lyrics response carries, once it lands (null before): the official
     * lyrics for the owner, the displayed ones for a guest. Fresher than the library row.
     */
    get fetchedLyrics() {
      return fetched ? { synced: fetched.synced, plain: fetched.plain } : null;
    },
    get lyricsStatus() {
      return lyricsStatus;
    },
    get hasLyrics() {
      return hasLyrics;
    },
    get translationIsEnglish() {
      return translationIsEnglish;
    },
    get hasTranslation() {
      return hasTranslation;
    },
    get canTranscribe() {
      return canTranscribe;
    },
    get canTranslate() {
      return canTranslate;
    },
    get canEnhance() {
      return canEnhance;
    },
    get hasAiOutput() {
      return hasAiOutput;
    },
    get enhanceLabel() {
      return enhanceLabel;
    },
    get canCompare() {
      return canCompare;
    },
    get comparing() {
      return comparing;
    },
    get showAiInViewer() {
      return showAiInViewer;
    },
    get secondarySynced() {
      return secondarySynced;
    },
    get secondaryPlain() {
      return secondaryPlain;
    },
    get viewerProvenance() {
      return viewerProvenance;
    },
    get lrclibProvenance() {
      return lrclibProvenance;
    },
    get aiProvenance() {
      return aiProvenance;
    },
    get expandable() {
      return expandable;
    },
    get viewerDoc() {
      return viewerDoc;
    },
    get viewerKey() {
      return viewerKey;
    },

    /** Asks again for the song on screen after its load failed or was refused. */
    retry() {
      const id = song.id;
      if (own.songId === id && (own.load === 'failed' || own.load === 'refused')) load(own, id);
    },

    setLyricsView(view: LyricsViewMode) {
      own.lyricsView = view;
    },

    toggleCompare() {
      own.showCompare = !own.showCompare;
    },

    /**
     * Load any existing AI transcription + pronunciation/translation when the song changes, and
     * reset transient state so a prior song's data never bleeds into the next (the panel instance
     * is reused across songs). Keyed on plain fields (not $state) so the caller's `$effect` can't
     * re-trigger itself; a repeat call for the same song and flags is a no-op.
     *
     * It always asks the server, even when the library row says the song has no lyrics: the
     * background AI sync gives songs lyrics while the app holds an older copy of the library.
     */
    syncToSong() {
      const current = song;
      const id = current.id;
      const key = lyricsFetchKey(current);
      if (fetchedForKey === key) return;
      fetchedForKey = key;
      if (loadedForSongId !== id) {
        loadedForSongId = id;
        own = freshState(current);
        // A pending banner reset from the previous song must not fire onto this one's fresh state.
        if (enhanceTimer) clearTimeout(enhanceTimer);
        enhanceTimer = null;
        const last = api.lastFetchedTrackLyrics?.(id);
        if (last) apply(own, last);
      }
      load(own, id);
    },

    /**
     * The one AI lyrics action: re-sync the timings, then generate the pronunciation guide and
     * English translation — no second click. Either half can be unavailable (provider not
     * configured, nothing to translate), and a failed transcription still lets the translation run
     * off the existing lyrics, so the outcome is reported per stage rather than as a single
     * pass/fail.
     */
    async enhance() {
      // The run belongs to the song it started on: `song` follows whatever is on screen.
      const id = song.id;
      const state = own;
      if (enhanceBusy || !live(state)) return;
      if (enhanceTimer) clearTimeout(enhanceTimer);
      enhanceTimer = null;
      state.enhanceError = null;
      state.enhanceStep = null;
      state.enhanceTotalSteps = null;

      const plannedTotal = (canTranscribe ? 1 : 0) + (canTranslate ? 1 : 0);
      let step = 0;

      let transcribeFailure: string | null = null;
      if (canTranscribe) {
        step += 1;
        state.enhanceState = 'transcribing';
        state.enhanceStep = step;
        state.enhanceTotalSteps = plannedTotal;
        try {
          await runTranscribe(state, id);
        } catch (err) {
          transcribeFailure = err instanceof Error ? err.message : 'Transcription failed';
        }
      }
      if (!live(state)) return; // navigated away mid-run

      let translateFailure: string | null = null;
      if (canTranslate) {
        step += 1;
        state.enhanceState = 'translating';
        state.enhanceStep = step;
        state.enhanceTotalSteps = Math.max(plannedTotal, step);
        try {
          await runTranslate(state, id);
        } catch (err) {
          translateFailure = err instanceof Error ? err.message : 'Translation failed';
        }
      }
      if (!live(state)) return;

      state.enhanceStep = null;
      state.enhanceTotalSteps = null;

      // A failed re-sync is the outcome to report even when the translation landed: the timing is what the
      // button is pressed for, and "Done" over unchanged lyrics reads as "the AI found nothing to fix". It
      // stays up until the next run or another song, since it may say when to try again.
      const failure = transcribeFailure
        ? `Couldn't re-sync the lyrics. ${transcribeFailure}`
        : translateFailure;
      if (failure) {
        state.enhanceState = 'error';
        state.enhanceError = failure;
        return;
      }
      state.enhanceState = 'success';
      settleEnhance(3000);
    },

    setPreferred
  };

  /** Choose the player default; optimistic, reverting on failure, regenerating a stale translation. */
  async function setPreferred(source: LyricsSource) {
    const id = song.id;
    const state = own;
    if (!live(state)) return;
    if (state.preferredSource === source || state.preferSaving) return;
    const previous = state.preferredSource;
    state.preferredSource = source; // optimistic
    state.preferSaving = true;
    try {
      const r = await api.setPreferredLyricsSource(id, source);
      if (!wroteFor(state, id)) return; // another song, or a newer visit to this one, is on screen
      edits += 1;
      // The flip changed which lyrics are displayed — regenerate a now-stale translation so the
      // stacked pronunciation/translation always matches what's on screen. (False also syncs:
      // flipping back to the source the translation was generated from makes it fresh again.)
      if (state.translation != null) {
        state.translationStale = r.lyricsTranslationStale === true;
        if (state.translationStale && !enhanceBusy) {
          if (enhanceTimer) clearTimeout(enhanceTimer);
          enhanceTimer = null;
          state.enhanceError = null;
          state.enhanceState = 'translating';
          state.enhanceStep = 1;
          state.enhanceTotalSteps = 1;
          void runTranslate(state, id)
            .then(() => {
              if (!live(state)) return;
              state.enhanceState = 'success';
              state.enhanceStep = null;
              state.enhanceTotalSteps = null;
              settleEnhance(3000);
            })
            .catch((err) => {
              if (!live(state)) return;
              state.enhanceState = 'error';
              state.enhanceStep = null;
              state.enhanceTotalSteps = null;
              state.enhanceError = err instanceof Error ? err.message : 'Translation failed';
              settleEnhance(6000);
            });
        }
      }
    } catch (err) {
      if (live(state)) {
        state.preferredSource = previous; // revert on failure
        const description =
          err instanceof Error && err.message.trim() ? err.message.trim() : undefined;
        toast.error("Couldn't switch lyrics source", {
          description,
          action: {
            label: 'Retry',
            onClick: () => {
              if (!live(state)) return;
              void setPreferred(source);
            }
          }
        });
      }
    } finally {
      state.preferSaving = false;
    }
  }
}

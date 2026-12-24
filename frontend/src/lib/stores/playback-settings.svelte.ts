import { browser } from '$app/env';
import {
  clampPreampDb,
  DEFAULT_NORMALIZATION_SETTINGS,
  PREAMP_STEP_DB,
  type NormalizationMode,
  type PlaybackNormalizationSettings
} from '#lib/audio/replay-gain.ts';
import {
  clampCrossfadeSeconds,
  CROSSFADE_STEP_SECONDS,
  DEFAULT_TRANSITION_SETTINGS,
  type PlaybackTransitionSettings
} from '#lib/audio/transitions.ts';

const STORAGE_KEY = 'musichoarder.playback.normalization.v1';
const TRANSITIONS_STORAGE_KEY = 'musichoarder.playback.transitions.v1';

const VALID_MODES = new Set<NormalizationMode>(['auto', 'track', 'album']);

type ChangeListener = (settings: PlaybackNormalizationSettings) => void;

function readStoredTransitions(storage: Storage | null): PlaybackTransitionSettings {
  if (!storage) return { ...DEFAULT_TRANSITION_SETTINGS };
  try {
    const raw = storage.getItem(TRANSITIONS_STORAGE_KEY);
    if (!raw) return { ...DEFAULT_TRANSITION_SETTINGS };
    const parsed = JSON.parse(raw) as Partial<PlaybackTransitionSettings> | null;
    if (!parsed || typeof parsed !== 'object') return { ...DEFAULT_TRANSITION_SETTINGS };
    return {
      crossfadeSeconds:
        typeof parsed.crossfadeSeconds === 'number'
          ? clampCrossfadeSeconds(parsed.crossfadeSeconds)
          : DEFAULT_TRANSITION_SETTINGS.crossfadeSeconds,
      preserveAlbumGapless:
        typeof parsed.preserveAlbumGapless === 'boolean'
          ? parsed.preserveAlbumGapless
          : DEFAULT_TRANSITION_SETTINGS.preserveAlbumGapless
    };
  } catch {
    return { ...DEFAULT_TRANSITION_SETTINGS };
  }
}

function readStoredSettings(storage: Storage | null): PlaybackNormalizationSettings {
  if (!storage) return { ...DEFAULT_NORMALIZATION_SETTINGS };
  try {
    const raw = storage.getItem(STORAGE_KEY);
    if (!raw) return { ...DEFAULT_NORMALIZATION_SETTINGS };
    const parsed = JSON.parse(raw) as Partial<PlaybackNormalizationSettings> | null;
    if (!parsed || typeof parsed !== 'object') return { ...DEFAULT_NORMALIZATION_SETTINGS };
    const mode =
      typeof parsed.mode === 'string' && VALID_MODES.has(parsed.mode as NormalizationMode)
        ? (parsed.mode as NormalizationMode)
        : DEFAULT_NORMALIZATION_SETTINGS.mode;
    return {
      enabled:
        typeof parsed.enabled === 'boolean'
          ? parsed.enabled
          : DEFAULT_NORMALIZATION_SETTINGS.enabled,
      mode,
      preventClipping:
        typeof parsed.preventClipping === 'boolean'
          ? parsed.preventClipping
          : DEFAULT_NORMALIZATION_SETTINGS.preventClipping,
      untaggedPreampDb:
        typeof parsed.untaggedPreampDb === 'number'
          ? clampPreampDb(parsed.untaggedPreampDb)
          : DEFAULT_NORMALIZATION_SETTINGS.untaggedPreampDb
    };
  } catch {
    return { ...DEFAULT_NORMALIZATION_SETTINGS };
  }
}

function getLocalStorage(): Storage | null {
  if (!browser) return null;
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

const initial = readStoredSettings(getLocalStorage());
const initialTransitions = readStoredTransitions(getLocalStorage());

let enabled = $state(initial.enabled);
let mode = $state<NormalizationMode>(initial.mode);
let preventClipping = $state(initial.preventClipping);
let untaggedPreampDb = $state(initial.untaggedPreampDb);
let crossfadeSeconds = $state(initialTransitions.crossfadeSeconds);
let preserveAlbumGapless = $state(initialTransitions.preserveAlbumGapless);

const listeners = new Set<ChangeListener>();

function snapshot(): PlaybackNormalizationSettings {
  return { enabled, mode, preventClipping, untaggedPreampDb };
}

function transitionSnapshot(): PlaybackTransitionSettings {
  return { crossfadeSeconds, preserveAlbumGapless };
}

function persistAndNotify() {
  const current = snapshot();
  const transitions = transitionSnapshot();
  const storage = getLocalStorage();
  if (storage) {
    try {
      storage.setItem(STORAGE_KEY, JSON.stringify(current));
      storage.setItem(TRANSITIONS_STORAGE_KEY, JSON.stringify(transitions));
    } catch {
      // Storage full or blocked: keep in-memory state.
    }
  }
  for (const listener of listeners) {
    listener(current);
  }
}

export const playbackSettingsStore = {
  get enabled() {
    return enabled;
  },
  get mode() {
    return mode;
  },
  get preventClipping() {
    return preventClipping;
  },
  get untaggedPreampDb() {
    return untaggedPreampDb;
  },
  get crossfadeSeconds() {
    return crossfadeSeconds;
  },
  get preserveAlbumGapless() {
    return preserveAlbumGapless;
  },
  get current(): PlaybackNormalizationSettings {
    return snapshot();
  },
  get transitions(): PlaybackTransitionSettings {
    return transitionSnapshot();
  },
  setEnabled(value: boolean) {
    if (enabled === value) return;
    enabled = value;
    persistAndNotify();
  },
  setMode(value: NormalizationMode) {
    if (!VALID_MODES.has(value) || mode === value) return;
    mode = value;
    persistAndNotify();
  },
  setPreventClipping(value: boolean) {
    if (preventClipping === value) return;
    preventClipping = value;
    persistAndNotify();
  },
  setUntaggedPreampDb(value: number) {
    const clamped = clampPreampDb(value);
    if (untaggedPreampDb === clamped) return;
    untaggedPreampDb = clamped;
    persistAndNotify();
  },
  stepUntaggedPreamp(direction: -1 | 1) {
    this.setUntaggedPreampDb(untaggedPreampDb + direction * PREAMP_STEP_DB);
  },
  setCrossfadeSeconds(value: number) {
    const clamped = clampCrossfadeSeconds(value);
    if (crossfadeSeconds === clamped) return;
    crossfadeSeconds = clamped;
    persistAndNotify();
  },
  stepCrossfadeSeconds(direction: -1 | 1) {
    this.setCrossfadeSeconds(crossfadeSeconds + direction * CROSSFADE_STEP_SECONDS);
  },
  setPreserveAlbumGapless(value: boolean) {
    if (preserveAlbumGapless === value) return;
    preserveAlbumGapless = value;
    persistAndNotify();
  },
  subscribe(listener: ChangeListener): () => void {
    listeners.add(listener);
    return () => {
      listeners.delete(listener);
    };
  },
  /** Reload from localStorage (used by tests). */
  reloadFromStorage(storage: Storage | null = getLocalStorage()) {
    const next = readStoredSettings(storage);
    const nextTransitions = readStoredTransitions(storage);
    enabled = next.enabled;
    mode = next.mode;
    preventClipping = next.preventClipping;
    untaggedPreampDb = next.untaggedPreampDb;
    crossfadeSeconds = nextTransitions.crossfadeSeconds;
    preserveAlbumGapless = nextTransitions.preserveAlbumGapless;
  },
  /** Reset to defaults without writing to storage (used by tests). */
  resetForTest() {
    enabled = DEFAULT_NORMALIZATION_SETTINGS.enabled;
    mode = DEFAULT_NORMALIZATION_SETTINGS.mode;
    preventClipping = DEFAULT_NORMALIZATION_SETTINGS.preventClipping;
    untaggedPreampDb = DEFAULT_NORMALIZATION_SETTINGS.untaggedPreampDb;
    crossfadeSeconds = DEFAULT_TRANSITION_SETTINGS.crossfadeSeconds;
    preserveAlbumGapless = DEFAULT_TRANSITION_SETTINGS.preserveAlbumGapless;
    const storage = getLocalStorage();
    try {
      storage?.removeItem(STORAGE_KEY);
      storage?.removeItem(TRANSITIONS_STORAGE_KEY);
    } catch {
      // ignore
    }
  }
};

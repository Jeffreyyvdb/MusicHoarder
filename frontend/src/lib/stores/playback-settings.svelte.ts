import { browser } from '$app/env';
import {
  clampBandGainDb,
  DEFAULT_EQUALIZER_SETTINGS,
  EQUALIZER_BAND_COUNT,
  FLAT_EQUALIZER_BANDS,
  getPresetBands,
  isBuiltInPreset,
  isFlatEqualizer,
  normalizeEqualizerBands,
  VALID_EQUALIZER_PRESETS,
  type EqualizerBands,
  type EqualizerPresetId,
  type EqualizerSettings
} from '#lib/audio/equalizer.ts';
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
const EQUALIZER_STORAGE_KEY = 'musichoarder.playback.equalizer.v1';

const VALID_MODES = new Set<NormalizationMode>(['auto', 'track', 'album']);

type ChangeListener = (settings: PlaybackNormalizationSettings) => void;
type EqualizerChangeListener = (settings: EqualizerSettings) => void;

interface EqualizerUndoSnapshot {
  preset: EqualizerPresetId;
  bands: EqualizerBands;
}

/** The object stored under `key`, or null when there is none that can be read. */
function readObject<T>(storage: Storage | null, key: string): Partial<T> | null {
  try {
    const parsed = JSON.parse(storage?.getItem(key) ?? 'null') as Partial<T> | null;
    return parsed && typeof parsed === 'object' ? parsed : null;
  } catch {
    return null;
  }
}

function readStoredTransitions(storage: Storage | null): PlaybackTransitionSettings {
  const parsed = readObject<PlaybackTransitionSettings>(storage, TRANSITIONS_STORAGE_KEY);
  if (!parsed) return { ...DEFAULT_TRANSITION_SETTINGS };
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
}

function readStoredSettings(storage: Storage | null): PlaybackNormalizationSettings {
  const parsed = readObject<PlaybackNormalizationSettings>(storage, STORAGE_KEY);
  if (!parsed) return { ...DEFAULT_NORMALIZATION_SETTINGS };
  const mode =
    typeof parsed.mode === 'string' && VALID_MODES.has(parsed.mode as NormalizationMode)
      ? (parsed.mode as NormalizationMode)
      : DEFAULT_NORMALIZATION_SETTINGS.mode;
  return {
    enabled:
      typeof parsed.enabled === 'boolean' ? parsed.enabled : DEFAULT_NORMALIZATION_SETTINGS.enabled,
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
}

function readStoredEqualizer(storage: Storage | null): EqualizerSettings {
  const parsed = readObject<EqualizerSettings>(storage, EQUALIZER_STORAGE_KEY);
  if (!parsed) {
    return {
      ...DEFAULT_EQUALIZER_SETTINGS,
      bands: [...FLAT_EQUALIZER_BANDS] as EqualizerBands,
      customBands: [...FLAT_EQUALIZER_BANDS] as EqualizerBands
    };
  }
  const preset: EqualizerPresetId =
    typeof parsed.preset === 'string' &&
    VALID_EQUALIZER_PRESETS.has(parsed.preset as EqualizerPresetId)
      ? (parsed.preset as EqualizerPresetId)
      : DEFAULT_EQUALIZER_SETTINGS.preset;
  const bands = Array.isArray(parsed.bands)
    ? normalizeEqualizerBands(parsed.bands)
    : isBuiltInPreset(preset)
      ? getPresetBands(preset)
      : ([...FLAT_EQUALIZER_BANDS] as EqualizerBands);
  const customBands = Array.isArray(parsed.customBands)
    ? normalizeEqualizerBands(parsed.customBands)
    : preset === 'custom'
      ? ([...bands] as EqualizerBands)
      : ([...FLAT_EQUALIZER_BANDS] as EqualizerBands);
  return {
    enabled:
      typeof parsed.enabled === 'boolean' ? parsed.enabled : DEFAULT_EQUALIZER_SETTINGS.enabled,
    preset,
    bands,
    customBands
  };
}

function getLocalStorage(): Storage | null {
  if (!browser) return null;
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

const initialStorage = getLocalStorage();
const initial = readStoredSettings(initialStorage);
const initialTransitions = readStoredTransitions(initialStorage);
const initialEq = readStoredEqualizer(initialStorage);

let enabled = $state(initial.enabled);
let mode = $state<NormalizationMode>(initial.mode);
let preventClipping = $state(initial.preventClipping);
let untaggedPreampDb = $state(initial.untaggedPreampDb);
let crossfadeSeconds = $state(initialTransitions.crossfadeSeconds);
let preserveAlbumGapless = $state(initialTransitions.preserveAlbumGapless);

let equalizerEnabled = $state(initialEq.enabled);
let equalizerPreset = $state<EqualizerPresetId>(initialEq.preset);
let equalizerBands = $state<EqualizerBands>(initialEq.bands);
let equalizerCustomBands = $state<EqualizerBands>(initialEq.customBands);
let equalizerResetUndo = $state<EqualizerUndoSnapshot | null>(null);

const listeners = new Set<ChangeListener>();
const equalizerListeners = new Set<EqualizerChangeListener>();

function snapshot(): PlaybackNormalizationSettings {
  return { enabled, mode, preventClipping, untaggedPreampDb };
}

function transitionSnapshot(): PlaybackTransitionSettings {
  return { crossfadeSeconds, preserveAlbumGapless };
}

function equalizerSnapshot(): EqualizerSettings {
  return {
    enabled: equalizerEnabled,
    preset: equalizerPreset,
    bands: [...equalizerBands] as EqualizerBands,
    customBands: [...equalizerCustomBands] as EqualizerBands
  };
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

function persistEqualizerAndNotify() {
  const current = equalizerSnapshot();
  const storage = getLocalStorage();
  if (storage) {
    try {
      storage.setItem(EQUALIZER_STORAGE_KEY, JSON.stringify(current));
    } catch {
      // Storage full or blocked: keep in-memory state.
    }
  }
  for (const listener of equalizerListeners) {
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
  get equalizerEnabled() {
    return equalizerEnabled;
  },
  get equalizerPreset() {
    return equalizerPreset;
  },
  get equalizerBands(): readonly number[] {
    return equalizerBands;
  },
  get equalizerCustomBands(): readonly number[] {
    return equalizerCustomBands;
  },
  get hasCustomEqualizer(): boolean {
    return !isFlatEqualizer(equalizerCustomBands);
  },
  get canUndoEqualizerReset(): boolean {
    return equalizerResetUndo !== null;
  },
  get equalizer(): EqualizerSettings {
    return equalizerSnapshot();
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
  setEqualizerEnabled(value: boolean) {
    if (equalizerEnabled === value) return;
    equalizerEnabled = value;
    persistEqualizerAndNotify();
  },
  setEqualizerPreset(preset: EqualizerPresetId) {
    if (!VALID_EQUALIZER_PRESETS.has(preset)) return;
    if (isBuiltInPreset(preset)) {
      const nextBands = getPresetBands(preset);
      const bandsChanged = nextBands.some((gain, i) => equalizerBands[i] !== gain);
      if (equalizerPreset === preset && !bandsChanged) return;
      equalizerResetUndo = null;
      equalizerPreset = preset;
      equalizerBands = nextBands;
      persistEqualizerAndNotify();
      return;
    }
    const nextBands = [...equalizerCustomBands] as EqualizerBands;
    const bandsChanged = nextBands.some((gain, i) => equalizerBands[i] !== gain);
    if (equalizerPreset === preset && !bandsChanged) return;
    equalizerResetUndo = null;
    equalizerPreset = preset;
    equalizerBands = nextBands;
    persistEqualizerAndNotify();
  },
  setEqualizerBand(index: number, gainDb: number) {
    if (!Number.isInteger(index) || index < 0 || index >= EQUALIZER_BAND_COUNT) return;
    const clamped = clampBandGainDb(gainDb);
    if (equalizerBands[index] === clamped && equalizerPreset === 'custom') return;
    const nextBands = [...equalizerBands] as EqualizerBands;
    nextBands[index] = clamped;
    equalizerResetUndo = null;
    equalizerBands = nextBands;
    equalizerCustomBands = [...nextBands] as EqualizerBands;
    equalizerPreset = 'custom';
    persistEqualizerAndNotify();
  },
  resetEqualizer() {
    const alreadyFlat = equalizerPreset === 'flat' && equalizerBands.every((gain) => gain === 0);
    if (alreadyFlat) return;
    equalizerResetUndo = {
      preset: equalizerPreset,
      bands: [...equalizerBands] as EqualizerBands
    };
    equalizerPreset = 'flat';
    equalizerBands = [...FLAT_EQUALIZER_BANDS] as EqualizerBands;
    persistEqualizerAndNotify();
  },
  undoEqualizerReset() {
    if (!equalizerResetUndo) return;
    const { preset, bands } = equalizerResetUndo;
    equalizerResetUndo = null;
    equalizerPreset = preset;
    equalizerBands = [...bands] as EqualizerBands;
    if (preset === 'custom') {
      equalizerCustomBands = [...bands] as EqualizerBands;
    }
    persistEqualizerAndNotify();
  },
  subscribe(listener: ChangeListener): () => void {
    listeners.add(listener);
    return () => {
      listeners.delete(listener);
    };
  },
  subscribeEqualizer(listener: EqualizerChangeListener): () => void {
    equalizerListeners.add(listener);
    return () => {
      equalizerListeners.delete(listener);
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

    const nextEq = readStoredEqualizer(storage);
    equalizerEnabled = nextEq.enabled;
    equalizerPreset = nextEq.preset;
    equalizerBands = nextEq.bands;
    equalizerCustomBands = nextEq.customBands;
    equalizerResetUndo = null;
  },
  /** Resets to defaults and removes the stored keys, without notifying listeners. */
  resetForTest() {
    this.reloadFromStorage(null);

    const storage = getLocalStorage();
    try {
      storage?.removeItem(STORAGE_KEY);
      storage?.removeItem(TRANSITIONS_STORAGE_KEY);
      storage?.removeItem(EQUALIZER_STORAGE_KEY);
    } catch {
      // ignore
    }
  }
};

import { browser } from '$app/env';
import { nativePlugin } from '#lib/native/shell.ts';
import {
  classifyBrowserConnection,
  classifyCapacitorConnection,
  DEFAULT_PLAYBACK_QUALITY_PREFS,
  isCellularActive,
  readPlaybackQualityPrefs,
  resolveActiveQuality,
  writePlaybackQualityPrefs,
  type BrowserNetworkConnection,
  type NetworkKind,
  type PlaybackQualityPrefs,
  type StreamQuality
} from '#lib/playback-quality.ts';

type QualityListener = () => void;

let prefs = $state<PlaybackQualityPrefs>({ ...DEFAULT_PLAYBACK_QUALITY_PREFS });
let networkKind = $state<NetworkKind>('unknown');
let initialized = false;
const listeners = new Set<QualityListener>();

function storageOrNull(): Storage | null {
  try {
    return typeof localStorage !== 'undefined' ? localStorage : null;
  } catch {
    return null;
  }
}

function browserConnection(): BrowserNetworkConnection | null {
  if (typeof navigator === 'undefined') return null;
  const nav = navigator as Navigator & {
    connection?: BrowserNetworkConnection;
    mozConnection?: BrowserNetworkConnection;
    webkitConnection?: BrowserNetworkConnection;
  };
  return nav.connection ?? nav.mozConnection ?? nav.webkitConnection ?? null;
}

function notify() {
  for (const listener of listeners) {
    try {
      listener();
    } catch {
      // One subscriber failing must not block others.
    }
  }
}

function setNetworkKind(next: NetworkKind) {
  if (networkKind === next) return;
  networkKind = next;
  notify();
}

function persistAndNotify(next: PlaybackQualityPrefs) {
  prefs = next;
  writePlaybackQualityPrefs(storageOrNull(), next);
  notify();
}

function startNetworkDetection() {
  if (!browser) return;

  const networkPlugin = nativePlugin('Network');
  if (networkPlugin) {
    void networkPlugin
      .call('getStatus')
      .then((status) => {
        if (status && typeof status === 'object') {
          setNetworkKind(
            classifyCapacitorConnection((status as { connectionType?: unknown }).connectionType)
          );
        }
      })
      .catch(() => {});

    networkPlugin.listen('networkStatusChange', (status) => {
      if (status && typeof status === 'object') {
        setNetworkKind(
          classifyCapacitorConnection((status as { connectionType?: unknown }).connectionType)
        );
      }
    });
    return;
  }

  const conn = browserConnection();
  if (!conn) return;
  setNetworkKind(classifyBrowserConnection(conn));
  conn.addEventListener?.('change', () => {
    setNetworkKind(classifyBrowserConnection(browserConnection()));
  });
}

function ensureInitialized() {
  if (initialized) return;
  initialized = true;
  if (!browser) return;
  prefs = readPlaybackQualityPrefs(storageOrNull());
  startNetworkDetection();
}

export const playbackQualityStore = {
  init(): void {
    ensureInitialized();
  },
  get cellularQuality(): StreamQuality {
    ensureInitialized();
    return prefs.cellularQuality;
  },
  get wifiQuality(): StreamQuality {
    ensureInitialized();
    return prefs.wifiQuality;
  },
  get skipSmallerFiles(): boolean {
    ensureInitialized();
    return prefs.skipSmallerFiles;
  },
  get cellularOverride(): boolean {
    ensureInitialized();
    return prefs.cellularOverride;
  },
  get networkKind(): NetworkKind {
    ensureInitialized();
    return networkKind;
  },
  get isCellular(): boolean {
    ensureInitialized();
    return isCellularActive(networkKind, prefs.cellularOverride);
  },
  get activeQuality(): StreamQuality {
    ensureInitialized();
    return resolveActiveQuality(prefs, networkKind);
  },
  setCellularQuality(quality: StreamQuality): void {
    ensureInitialized();
    if (prefs.cellularQuality === quality) return;
    persistAndNotify({ ...prefs, cellularQuality: quality });
  },
  setWifiQuality(quality: StreamQuality): void {
    ensureInitialized();
    if (prefs.wifiQuality === quality) return;
    persistAndNotify({ ...prefs, wifiQuality: quality });
  },
  setSkipSmallerFiles(skip: boolean): void {
    ensureInitialized();
    if (prefs.skipSmallerFiles === skip) return;
    persistAndNotify({ ...prefs, skipSmallerFiles: skip });
  },
  setCellularOverride(enabled: boolean): void {
    ensureInitialized();
    if (prefs.cellularOverride === enabled) return;
    persistAndNotify({ ...prefs, cellularOverride: enabled });
  },
  /** Updates the detected network kind (used by tests and network listeners). */
  setDetectedNetwork(kind: NetworkKind): void {
    ensureInitialized();
    setNetworkKind(kind);
  },
  /** Subscribe to quality or network-type changes (e.g. so the player refreshes its native queue). */
  subscribe(listener: QualityListener): () => void {
    ensureInitialized();
    listeners.add(listener);
    return () => {
      listeners.delete(listener);
    };
  },
  /** Reset store state for unit tests. */
  resetForTest(): void {
    prefs = { ...DEFAULT_PLAYBACK_QUALITY_PREFS };
    networkKind = 'unknown';
    initialized = false;
    listeners.clear();
  }
};

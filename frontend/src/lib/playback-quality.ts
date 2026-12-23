export type StreamBitrate = 128 | 192 | 256 | 320;
export type StreamQuality = 'original' | StreamBitrate;
export type NetworkKind = 'wifi' | 'cellular' | 'unknown';

export interface QualityOption {
  value: StreamQuality;
  label: string;
  hint?: string;
}

export const STREAM_QUALITY_OPTIONS: readonly QualityOption[] = [
  { value: 'original', label: 'Original', hint: 'Lossless / source' },
  { value: 320, label: '320 kbps' },
  { value: 256, label: '256 kbps' },
  { value: 192, label: '192 kbps', hint: 'Recommended' },
  { value: 128, label: '128 kbps', hint: 'Lowest data use' }
];

export interface PlaybackQualityPrefs {
  cellularQuality: StreamQuality;
  wifiQuality: StreamQuality;
  skipSmallerFiles: boolean;
  cellularOverride: boolean;
}

export const DEFAULT_PLAYBACK_QUALITY_PREFS: PlaybackQualityPrefs = {
  cellularQuality: 192,
  wifiQuality: 'original',
  skipSmallerFiles: true,
  cellularOverride: false
};

export const PLAYBACK_QUALITY_STORAGE_KEY = 'mh:playback-quality';

export function isStreamQuality(value: unknown): value is StreamQuality {
  return value === 'original' || value === 128 || value === 192 || value === 256 || value === 320;
}

export function formatStreamQuality(quality: StreamQuality): string {
  return quality === 'original' ? 'Original' : `${quality} kbps`;
}

export function readPlaybackQualityPrefs(storage: Storage | null): PlaybackQualityPrefs {
  try {
    const raw = storage?.getItem(PLAYBACK_QUALITY_STORAGE_KEY);
    if (!raw) return { ...DEFAULT_PLAYBACK_QUALITY_PREFS };
    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed !== 'object' || parsed === null) return { ...DEFAULT_PLAYBACK_QUALITY_PREFS };
    const record = parsed as Record<string, unknown>;
    return {
      cellularQuality: isStreamQuality(record.cellularQuality)
        ? record.cellularQuality
        : DEFAULT_PLAYBACK_QUALITY_PREFS.cellularQuality,
      wifiQuality: isStreamQuality(record.wifiQuality)
        ? record.wifiQuality
        : DEFAULT_PLAYBACK_QUALITY_PREFS.wifiQuality,
      skipSmallerFiles:
        typeof record.skipSmallerFiles === 'boolean'
          ? record.skipSmallerFiles
          : DEFAULT_PLAYBACK_QUALITY_PREFS.skipSmallerFiles,
      cellularOverride:
        typeof record.cellularOverride === 'boolean'
          ? record.cellularOverride
          : DEFAULT_PLAYBACK_QUALITY_PREFS.cellularOverride
    };
  } catch {
    return { ...DEFAULT_PLAYBACK_QUALITY_PREFS };
  }
}

export function writePlaybackQualityPrefs(
  storage: Storage | null,
  prefs: PlaybackQualityPrefs
): void {
  try {
    storage?.setItem(PLAYBACK_QUALITY_STORAGE_KEY, JSON.stringify(prefs));
  } catch {
    // Quota or private-browsing mode: keep preferences in memory for this session.
  }
}

export interface BrowserNetworkConnection {
  type?: string;
  effectiveType?: string;
  saveData?: boolean;
  addEventListener?: (type: 'change', listener: () => void) => void;
  removeEventListener?: (type: 'change', listener: () => void) => void;
}

/**
 * Classifies a Capacitor Network plugin `connectionType` string (`wifi`, `cellular`, `none`, `unknown`).
 */
export function classifyCapacitorConnection(connectionType: unknown): NetworkKind {
  if (typeof connectionType !== 'string') return 'unknown';
  const normalized = connectionType.toLowerCase();
  if (normalized === 'cellular') return 'cellular';
  if (normalized === 'wifi' || normalized === 'ethernet') return 'wifi';
  return 'unknown';
}

/**
 * Classifies `navigator.connection` (Network Information API) when available.
 * Returns `'unknown'` when the browser does not report a link type (e.g. Safari, Firefox, desktop Chrome).
 */
export function classifyBrowserConnection(
  connection: BrowserNetworkConnection | null | undefined
): NetworkKind {
  if (!connection) return 'unknown';
  const type = typeof connection.type === 'string' ? connection.type.toLowerCase() : '';
  if (type === 'cellular') return 'cellular';
  if (type === 'wifi' || type === 'ethernet') return 'wifi';
  if (connection.saveData === true) return 'cellular';
  return 'unknown';
}

/**
 * Resolves whether the player should currently use the cellular bitrate cap.
 */
export function isCellularActive(networkKind: NetworkKind, cellularOverride: boolean): boolean {
  if (cellularOverride) return true;
  return networkKind === 'cellular';
}

export function resolveActiveQuality(
  prefs: PlaybackQualityPrefs,
  networkKind: NetworkKind
): StreamQuality {
  return isCellularActive(networkKind, prefs.cellularOverride)
    ? prefs.cellularQuality
    : prefs.wifiQuality;
}

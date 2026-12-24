import { requestJson } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

export type ApiOverviewActivity = {
  id: string;
  kind: 'added' | 'matched' | 'review' | 'failed';
  at: string;
  time: string;
  subject:
    | { type: 'song'; songId: number; title: string; artist?: string | null }
    | { type: 'album'; album: string; artist?: string | null; count: number };
};

export interface ApiOverviewScan {
  scanId: string;
  totalFiles: number;
  processed: number;
  newFiles: number;
  changedFiles: number;
  skippedFiles: number;
  failedFiles: number;
  isComplete: boolean;
  startedAt: string;
  completedAt?: string | null;
}

export interface ApiOverviewEnrichment {
  runId: string;
  totalTracks: number;
  processed: number;
  enriched: number;
  failed: number;
  needsReview: number;
  isComplete: boolean;
  startedAt: string;
  completedAt?: string | null;
}

export interface ApiOverview {
  sourcePath: string;
  destinationPath: string;
  scan?: ApiOverviewScan | null;
  enrichment?: ApiOverviewEnrichment | null;
  job: {
    status: 'running' | 'completed';
    startedAt: string;
    tracksDiscovered: number;
    tracksProcessed: number;
    tracksFingerprinted: number;
    tracksEnriched: number;
    tracksBuildEligible: number;
    tracksCopied: number;
    tracksReview: number;
    tracksFailed: number;
  };
  recentActivity: ApiOverviewActivity[];
}

export async function fetchOverview(): Promise<ApiOverview> {
  return requestJson<ApiOverview>('/overview');
}

// ── Storage usage (sidebar bar + breakdown dialog) ──────────────────────────
// Measured on disk by the API's background walk of every managed folder; see
// MusicHoarder.Api/Storage. Keys are strings so a new server-side bucket never breaks a client.
export type StorageCategoryKey =
  | 'library'
  | 'source'
  | 'staging'
  | 'synced'
  | 'soulseekStaging'
  | 'videos'
  | 'covers'
  | 'thumbnailCache'
  | 'playlists'
  | 'untracked'
  | 'temp'
  | 'other';
export type StorageOriginKey =
  | 'spotifyLiked'
  | 'spotifyPlaylist'
  | 'deezerPlaylist'
  | 'youtubePlaylist'
  | 'directUrl'
  | 'albumCompletion'
  | 'artistRelease'
  | 'otherDownload'
  | 'synced'
  | 'local';
export interface StorageBucket<K extends string = string> {
  key: K;
  bytes: number;
  files: number;
}
export interface StorageVolume {
  samplePath: string;
  totalBytes: number;
  freeBytes: number;
}
export interface StorageRoot {
  key: string;
  path: string;
  exists: boolean;
  walked: boolean;
  skipped: string | null;
  bytes: number;
  files: number;
  untrackedAudioBytes: number;
  untrackedAudioFiles: number;
  durationMs: number;
  /** `samplePath` of the volume this root is on; null when it could not be probed. */
  volume: string | null;
}
export interface StorageUsageSnapshot {
  computedAtUtc: string;
  durationMs: number;
  managedBytes: number;
  volumes: StorageVolume[];
  roots: StorageRoot[];
  categories: StorageBucket<StorageCategoryKey>[];
  origins: StorageBucket<StorageOriginKey>[];
  duplicates: { bytes: number; tracks: number };
  lyrics: { approxTextBytes: number; tracksWithLyrics: number };
  reclaimable: {
    stagedSourceBytes: number;
    stagedSourceTracks: number;
    unavailableReason: string | null;
  };
}
export interface StorageUsageResponse {
  computing: boolean;
  snapshot: StorageUsageSnapshot | null;
  lastError: string | null;
}

export async function fetchStorageUsage(): Promise<StorageUsageResponse> {
  return requestJson<StorageUsageResponse>('/storage');
}

/** Asks the API to measure again. 409 (already measuring) surfaces as an ApiError. */
export async function refreshStorageUsage(): Promise<StorageUsageResponse> {
  return requestJson<StorageUsageResponse>('/storage/refresh', { method: 'POST' });
}

// ── Enrichment controller types & shell controls ─────────────────────────────

export interface StepSnapshot {
  status: string;
  isPaused: boolean;
}

/** Real-time progress snapshot emitted by the SSE stream and the status endpoint. */
export interface ProgressSnapshot {
  status: string;
  jobId: string | null;
  startedAt: string | null;
  completedAt: string | null;
  isComplete: boolean;
  discovered: number;
  scanned: number;
  fingerprinted: number;
  enriched: number;
  needsReview: number;
  built: number;
  failed: number;
  scan: StepSnapshot;
  fingerprint: StepSnapshot;
  enrich: StepSnapshot;
  build: StepSnapshot;
  downloaded?: number;
  download?: StepSnapshot | null;
}

/**
 * Stops EVERY running step (scan, fingerprint, enrich, build, download, purge) — the endpoint has no
 * per-step form — and drains the enrichment queue. Nothing is paused afterwards: auto-scan and new
 * downloads can start the steps again. A build stopped mid-copy can leave its temporary file in the
 * destination folder.
 */
export async function cancelJob(): Promise<{ message: string }> {
  return requestJson<{ message: string }>('/api/enrichment/cancel', { method: 'POST' });
}

export type PipelineStep = 'scan' | 'fingerprint' | 'enrich' | 'build' | 'download';

/**
 * Pause one step: sets its paused flag (auto-triggers skip it) and cancels its in-flight job. Scan,
 * fingerprint and build jobs wind down and report Paused; enrichment workers instead hold their
 * queue and wait, so a paused Enrich step keeps reporting Running with `isPaused` set.
 */
export async function pauseStep(step: PipelineStep): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/enrichment/pause?step=${step}`, { method: 'POST' });
}

/** Clear a step's paused flag. It does not start a job — the next auto-trigger does. */
export async function resumeStep(step: PipelineStep): Promise<{ message: string }> {
  return requestJson<{ message: string }>(`/api/enrichment/resume?step=${step}`, {
    method: 'POST'
  });
}

export interface LibraryAvailability {
  sourceAvailable: boolean;
  destinationAvailable: boolean;
  sourceDirectory: string;
  destinationDirectory: string;
  checkedAtUtc: string;
}

export async function fetchLibraryAvailability(): Promise<LibraryAvailability> {
  return requestJson<LibraryAvailability>('/api/enrichment/library-availability');
}

/**
 * Opens an SSE connection to `/api/enrichment/progress`.
 * Calls `onSnapshot` for every event, and `onClose` when the server closes
 * the stream (job completed) or a connection error occurs.
 *
 * Returns a cleanup function that closes the EventSource.
 */
export function openProgressStream(
  onSnapshot: (snapshot: ProgressSnapshot) => void,
  onClose?: () => void
): () => void {
  const es = new EventSource(`${API_PREFIX}/api/enrichment/progress`);

  let parseFailures = 0;
  es.onmessage = (event) => {
    try {
      onSnapshot(JSON.parse(event.data as string) as ProgressSnapshot);
      parseFailures = 0;
    } catch {
      parseFailures += 1;
      console.warn(`progress stream: dropped malformed snapshot (${parseFailures})`);
      if (parseFailures >= 3) {
        es.close();
        onClose?.(); // callers already treat onClose as "stream ended" and refetch status
      }
    }
  };

  es.onerror = () => {
    es.close();
    onClose?.();
  };

  return () => es.close();
}

// ── Shell inbox counts & quality progress ────────────────────────────────────

/** How many suggestions the Inbox's two name queues hold. */
export interface InboxNameCounts {
  /** Artist names: variant-spelling clusters plus combined credits. */
  artists: number;
  /** Album names: split albums plus duplicate-name pairs. */
  albums: number;
}

/**
 * The Artist names and Album names counts, without their reports. For the shell's badges, which
 * show two numbers on every page: each of the three reports behind them makes the server walk the
 * whole library, and this counts all three from one walk.
 */
export async function fetchInboxNameCounts(): Promise<InboxNameCounts> {
  return requestJson<InboxNameCounts>('/api/inbox/name-counts');
}

/** How many items the Inbox's two server-counted decision queues hold. */
export interface InboxDecisionCounts {
  /** Duplicate tracks: active duplicate groups. */
  dupes: number;
  /** AI flagged: latest grades with Wrong or Questionable verdict. */
  ai: number;
}

/**
 * The Duplicate tracks and AI flagged counts, without loading the duplicate report or quality
 * overview. Used by the shell's nav badges on every page load.
 */
export async function fetchInboxDecisionCounts(): Promise<InboxDecisionCounts> {
  return requestJson<InboxDecisionCounts>('/api/inbox/decision-counts');
}

export interface QualityProgress {
  active: boolean;
  aiGradingConfigured?: boolean;
  aiGradingEnabled?: boolean;
  lastError?: { code: string; message: string; atUtc: string } | null;
  runId?: string;
  total?: number;
  processed?: number;
  graded?: number;
  skipped?: number;
  failed?: number;
  isComplete?: boolean;
  startedAt?: string;
  completedAt?: string | null;
}

export async function fetchQualityProgress(signal?: AbortSignal): Promise<QualityProgress> {
  return requestJson<QualityProgress>('/api/quality/progress', { signal });
}

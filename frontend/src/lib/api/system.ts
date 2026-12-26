import { requestJson, throwIfFailed } from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';

export type HealthCheckStatus = 'pass' | 'warning' | 'error';

export interface SystemHealthCheckItem {
  id: string;
  name: string;
  category: string;
  status: HealthCheckStatus;
  statusLabel: string;
  detail: string | null;
  message: string | null;
  remediation: string | null;
}

export interface SystemWarningItem {
  id: string;
  title: string;
  severity: 'warning' | 'info' | 'error';
  message: string;
  remediation: string | null;
}

export interface SystemCapabilitiesSnapshot {
  appVersion: string;
  autoStartPipeline: boolean;
  autoScanIntervalMinutes: number;
  scanSettleSeconds: number;
  spotifyProviderEnabled: boolean;
  acoustIdConfigured: boolean;
  wishlistDownloadsEnabled: boolean;
  autoDownloadWishlist: boolean;
  qualityGradingEnabled: boolean;
  qualityGradingConfigured: boolean;
  canonicalAlbumFetchEnabled: boolean;
  externalCoverArtEnabled: boolean;
  magicLinkConsoleFallback: boolean;
  slskdConfigured: boolean;
  storageMode: string;
}

export interface SystemHealthReport {
  checkedAtUtc: string;
  cached: boolean;
  cacheTtlSeconds: number;
  overallStatus: HealthCheckStatus;
  checks: SystemHealthCheckItem[];
  startupWarnings: SystemWarningItem[];
  capabilities: SystemCapabilitiesSnapshot;
}

export interface SystemLogEntry {
  id: number;
  timestampUtc: string;
  level: string;
  category: string;
  message: string;
  exception: string | null;
}

export interface SystemLogsResponse {
  entries: SystemLogEntry[];
  totalBuffered: number;
  totalMatched: number;
  maxEntries: number;
  maxBytes: number;
}

export interface SystemLogsQuery {
  minLevel?: string;
  search?: string;
  limit?: number;
}

export async function fetchSystemHealth(refresh = false): Promise<SystemHealthReport> {
  const query = refresh ? '?refresh=true' : '';
  return requestJson<SystemHealthReport>(`/api/system/health${query}`, { cache: 'no-store' });
}

export async function fetchSystemLogs(query: SystemLogsQuery = {}): Promise<SystemLogsResponse> {
  const params = new URLSearchParams();
  if (query.minLevel) params.set('minLevel', query.minLevel);
  if (query.search?.trim()) params.set('search', query.search.trim());
  if (query.limit) params.set('limit', String(query.limit));
  const qs = params.toString();
  return requestJson<SystemLogsResponse>(`/api/system/logs${qs ? `?${qs}` : ''}`, {
    cache: 'no-store'
  });
}

export function systemLogsDownloadUrl(query: SystemLogsQuery = {}): string {
  const params = new URLSearchParams();
  if (query.minLevel) params.set('minLevel', query.minLevel);
  if (query.search?.trim()) params.set('search', query.search.trim());
  params.set('download', 'true');
  return `${API_PREFIX}/api/system/logs?${params.toString()}`;
}

export function systemSupportBundleUrl(): string {
  return `${API_PREFIX}/api/system/support-bundle`;
}

async function downloadBinary(path: string, fallbackName: string): Promise<void> {
  const response = await fetch(`${API_PREFIX}${path}`, { cache: 'no-store' });
  await throwIfFailed(path, response);
  const blob = await response.blob();
  const disposition = response.headers.get('content-disposition') ?? '';
  const match = /filename="?([^";]+)"?/i.exec(disposition);
  const fileName = match?.[1] ?? fallbackName;

  const url = URL.createObjectURL(blob);
  try {
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    link.click();
  } finally {
    URL.revokeObjectURL(url);
  }
}

export async function downloadSupportBundle(): Promise<void> {
  const day = new Date().toISOString().slice(0, 10);
  await downloadBinary('/api/system/support-bundle', `musichoarder-support-bundle-${day}.zip`);
}

export async function downloadSystemLogs(query: SystemLogsQuery = {}): Promise<void> {
  const params = new URLSearchParams();
  if (query.minLevel) params.set('minLevel', query.minLevel);
  if (query.search?.trim()) params.set('search', query.search.trim());
  params.set('download', 'true');
  const day = new Date().toISOString().slice(0, 10);
  await downloadBinary(`/api/system/logs?${params.toString()}`, `musichoarder-logs-${day}.txt`);
}

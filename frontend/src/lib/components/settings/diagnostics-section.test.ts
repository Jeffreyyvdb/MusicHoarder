import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { SystemHealthReport, SystemLogsResponse } from '#lib/api/system.ts';
import DiagnosticsSection from './DiagnosticsSection.svelte';

const SAMPLE_HEALTH: SystemHealthReport = {
  checkedAtUtc: '2026-12-26T14:30:00Z',
  cached: false,
  cacheTtlSeconds: 30,
  overallStatus: 'warning',
  checks: [
    {
      id: 'fpcalc',
      name: 'fpcalc',
      category: 'binary',
      status: 'pass',
      statusLabel: 'Healthy',
      detail: 'v1.5.1',
      message: null,
      remediation: null
    },
    {
      id: 'ffmpeg',
      name: 'ffmpeg',
      category: 'binary',
      status: 'pass',
      statusLabel: 'Healthy',
      detail: 'v6.1.1',
      message: null,
      remediation: null
    },
    {
      id: 'yt-dlp',
      name: 'yt-dlp',
      category: 'binary',
      status: 'pass',
      statusLabel: 'Healthy',
      detail: '2026.11.04',
      message: null,
      remediation: null
    },
    {
      id: 'slskd',
      name: 'slskd',
      category: 'integration',
      status: 'pass',
      statusLabel: 'Connected',
      detail: 'http://slskd:5030',
      message: null,
      remediation: null
    },
    {
      id: 'mounts',
      name: 'Source & destination mounts',
      category: 'storage',
      status: 'pass',
      statusLabel: 'Healthy',
      detail: '1.4 TB free',
      message: null,
      remediation: null
    },
    {
      id: 'download-directory',
      name: 'Download directory',
      category: 'storage',
      status: 'warning',
      statusLabel: 'Warning',
      detail: null,
      message: 'Wishlist downloads enabled but DownloadDirectory is empty',
      remediation: 'Set MusicEnricher:DownloadDirectory to a writable staging folder.'
    }
  ],
  startupWarnings: [
    {
      id: 'magic-link-console-fallback',
      title: 'Console magic-link fallback active',
      severity: 'info',
      message: 'Sign-in links are written only to container stdout.',
      remediation: 'Configure a Resend API key under Keys and integrations.'
    }
  ],
  capabilities: {
    appVersion: '2.5.0',
    autoStartPipeline: true,
    autoScanIntervalMinutes: 15,
    scanSettleSeconds: 30,
    spotifyProviderEnabled: true,
    acoustIdConfigured: true,
    wishlistDownloadsEnabled: true,
    autoDownloadWishlist: false,
    qualityGradingEnabled: false,
    qualityGradingConfigured: false,
    canonicalAlbumFetchEnabled: true,
    externalCoverArtEnabled: true,
    magicLinkConsoleFallback: true,
    slskdConfigured: true,
    storageMode: 'Split'
  }
};

const SAMPLE_LOGS: SystemLogsResponse = {
  entries: [
    {
      id: 1,
      timestampUtc: '2026-12-26T14:22:09Z',
      level: 'Warning',
      category: 'MusicHoarder.Api.Download.WishlistDownloader',
      message: 'DownloadDirectory is empty; skipping queued item [REDACTED]',
      exception: null
    },
    {
      id: 2,
      timestampUtc: '2026-12-26T14:35:04Z',
      level: 'Error',
      category: 'MusicHoarder.Api.Enrichment.AcoustIdClient',
      message: 'Fingerprint lookup timeout after 5000ms',
      exception: null
    }
  ],
  totalBuffered: 42,
  totalMatched: 2,
  maxEntries: 2000,
  maxBytes: 4194304
};

describe('DiagnosticsSection', () => {
  it('renders health checks, warning remediation, startup warnings, and support bundle action', () => {
    const { body } = render(DiagnosticsSection, {
      props: { initialHealth: SAMPLE_HEALTH, initialTab: 'health' }
    });

    expect(body).toContain('Re-check');
    expect(body).toContain('Download support bundle');
    expect(body).toContain('Health checks');
    expect(body).toContain('Application logs');
    expect(body).toContain('fpcalc');
    expect(body).toContain('v1.5.1');
    expect(body).toContain('ffmpeg');
    expect(body).toContain('yt-dlp');
    expect(body).toContain('slskd');
    expect(body).toContain('http://slskd:5030');
    expect(body).toContain('1.4 TB free');
    expect(body).toContain('Wishlist downloads enabled but DownloadDirectory is empty');
    expect(body).toContain('Set MusicEnricher:DownloadDirectory to a writable staging folder.');
    expect(body).toContain('Console magic-link fallback active');
    expect(body).toContain('Performance');
  });

  it('renders the filterable redacted log viewer when Application logs tab is active', () => {
    const { body } = render(DiagnosticsSection, {
      props: { initialHealth: SAMPLE_HEALTH, initialLogs: SAMPLE_LOGS, initialTab: 'logs' }
    });

    expect(body).toContain('Recent application logs');
    expect(body).toContain('Download .txt');
    expect(body).toContain('Warning &amp; Error');
    expect(body).toContain('[WARN]');
    expect(body).toContain(
      'WishlistDownloader: DownloadDirectory is empty; skipping queued item [REDACTED]'
    );
    expect(body).toContain('[ERR ]');
    expect(body).toContain('AcoustIdClient: Fingerprint lookup timeout after 5000ms');
  });
});

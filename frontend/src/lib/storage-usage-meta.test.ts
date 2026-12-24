import { describe, expect, it } from 'vitest';
import type { StorageRoot, StorageUsageSnapshot } from '#lib/api-client.ts';
import { libraryVolume, storageSummary, volumeLabel, volumeUsage } from './storage-usage-meta.ts';

const GIB = 1024 ** 3;

function root(key: string, volume: string | null): StorageRoot {
  return {
    key,
    path: `/${key}`,
    exists: true,
    walked: true,
    skipped: null,
    bytes: 0,
    files: 0,
    untrackedAudioBytes: 0,
    untrackedAudioFiles: 0,
    durationMs: 0,
    volume
  };
}

/** A nearly full drive with the library and downloads, beside a roomy one with the local files. */
function snapshot(roots: StorageRoot[]): StorageUsageSnapshot {
  return {
    computedAtUtc: '2026-01-01T00:00:00Z',
    durationMs: 0,
    managedBytes: 600 * GIB,
    volumes: [
      { samplePath: '/source', totalBytes: 300 * GIB, freeBytes: 200 * GIB },
      { samplePath: '/destination', totalBytes: 1000 * GIB, freeBytes: 100 * GIB }
    ],
    roots,
    categories: [
      { key: 'library', bytes: 450 * GIB, files: 1 },
      { key: 'source', bytes: 150 * GIB, files: 1 }
    ],
    origins: [],
    duplicates: { bytes: 0, tracks: 0 },
    lyrics: { approxTextBytes: 0, tracksWithLyrics: 0 },
    reclaimable: { stagedSourceBytes: 0, stagedSourceTracks: 0, unavailableReason: null }
  };
}

const twoDrives = snapshot([
  root('source', '/source'),
  root('destination', '/destination'),
  root('download', '/destination'),
  root('coverCache', '/source')
]);

describe('storage summary', () => {
  it('shows the drive the library is on, not the drives added up', () => {
    expect(storageSummary(twoDrives, false)).toEqual({
      label: '900 GB of 1000 GB',
      segments: [{ key: 'used', pct: 90, color: 'bg-warning' }]
    });
  });

  it('falls back to the downloads drive, then to what MusicHoarder manages', () => {
    const downloadsOnly = snapshot([root('destination', null), root('download', '/source')]);
    expect(storageSummary(downloadsOnly, false)?.label).toBe('100 GB of 300 GB');

    const unknown = storageSummary(snapshot([root('destination', null)]), false);
    expect(unknown?.label).toBe('600 GB');
    expect(unknown?.segments.map((s) => s.pct)).toEqual([75, 25]);
  });
});

describe('volumes', () => {
  it('says what each one holds', () => {
    expect(twoDrives.volumes.map((v) => volumeLabel(twoDrives, v))).toEqual([
      'Local files',
      'Library and downloads'
    ]);
    const cache = snapshot([root('coverCache', '/source')]);
    expect(volumeLabel(cache, cache.volumes[0])).toBe('The thumbnail cache');
  });

  it('is nearly full from 85%', () => {
    expect(libraryVolume(twoDrives)?.samplePath).toBe('/destination');
    const at = (freeBytes: number) =>
      volumeUsage({ samplePath: '/', totalBytes: 100, freeBytes }).nearlyFull;
    expect([at(16), at(15)]).toEqual([false, true]);
  });
});

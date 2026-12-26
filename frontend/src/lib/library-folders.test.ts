import { describe, expect, it } from 'vitest';
import type { LibraryFolderNode, LibraryFolderTrack } from '#lib/api/folders.ts';
import {
  filterFolderTracks,
  findFolderNode,
  folderBreadcrumbs,
  folderHref,
  folderPlaybackSource,
  formatFolderHeaderMeta,
  formatSubfolderRowMeta,
  formatTrackBadge,
  normalizeFolderPath,
  querySubfolders
} from './library-folders';

function folder(
  overrides: Partial<LibraryFolderNode> & { name: string; path: string }
): LibraryFolderNode {
  return {
    trackCount: 0,
    directTrackCount: 0,
    subfolderCount: 0,
    totalDurationSeconds: 0,
    latestAddedAtUtc: null,
    children: [],
    ...overrides
  };
}

function track(
  overrides: Partial<LibraryFolderTrack> & { id: number; title: string }
): LibraryFolderTrack {
  return {
    artist: 'DJ Koze',
    album: '2024 Sets',
    trackNumber: 1,
    discNumber: 1,
    durationSeconds: 258,
    extension: '.flac',
    hasCoverArt: true,
    coverVersion: 'abc123',
    coverUrl: '/songs/1/cover?v=abc123',
    replayGainTrackGain: null,
    replayGainTrackPeak: null,
    replayGainAlbumGain: null,
    replayGainAlbumPeak: null,
    addedAtUtc: '2026-03-01T00:00:00Z',
    ...overrides
  };
}

const sampleTree: LibraryFolderNode = folder({
  name: 'All folders',
  path: '',
  trackCount: 18,
  directTrackCount: 0,
  subfolderCount: 1,
  totalDurationSeconds: 4440,
  latestAddedAtUtc: '2026-04-01T12:00:00Z',
  children: [
    folder({
      name: 'Mixtapes',
      path: 'Mixtapes',
      trackCount: 18,
      subfolderCount: 1,
      totalDurationSeconds: 4440,
      latestAddedAtUtc: '2026-04-01T12:00:00Z',
      children: [
        folder({
          name: '2024 Sets',
          path: 'Mixtapes/2024 Sets',
          trackCount: 18,
          directTrackCount: 4,
          subfolderCount: 3,
          totalDurationSeconds: 4440,
          latestAddedAtUtc: '2026-04-01T12:00:00Z',
          children: [
            folder({
              name: 'Club Edits',
              path: 'Mixtapes/2024 Sets/Club Edits',
              trackCount: 6,
              directTrackCount: 6,
              totalDurationSeconds: 1680,
              latestAddedAtUtc: '2026-03-10T00:00:00Z'
            }),
            folder({
              name: 'Late Night Ambient',
              path: 'Mixtapes/2024 Sets/Late Night Ambient',
              trackCount: 7,
              directTrackCount: 7,
              totalDurationSeconds: 1860,
              latestAddedAtUtc: '2026-04-01T12:00:00Z'
            }),
            folder({
              name: 'Vinyl Rips',
              path: 'Mixtapes/2024 Sets/Vinyl Rips',
              trackCount: 5,
              directTrackCount: 5,
              totalDurationSeconds: 900,
              latestAddedAtUtc: '2026-02-01T00:00:00Z'
            })
          ]
        })
      ]
    })
  ]
});

describe('library-folders helpers', () => {
  it('normalizes relative paths and strips traversal segments', () => {
    expect(normalizeFolderPath('')).toBe('');
    expect(normalizeFolderPath('/Mixtapes\\2024 Sets/')).toBe('Mixtapes/2024 Sets');
    expect(normalizeFolderPath('../Mixtapes/./2024 Sets')).toBe('Mixtapes/2024 Sets');
  });

  it('builds breadcrumb trails from root to current folder', () => {
    expect(folderBreadcrumbs('')).toEqual([{ label: 'All folders', path: '' }]);
    expect(folderBreadcrumbs('Mixtapes/2024 Sets')).toEqual([
      { label: 'All folders', path: '' },
      { label: 'Mixtapes', path: 'Mixtapes' },
      { label: '2024 Sets', path: 'Mixtapes/2024 Sets' }
    ]);
  });

  it('finds nested folder nodes by relative path', () => {
    expect(findFolderNode(sampleTree, '')?.name).toBe('All folders');
    expect(findFolderNode(sampleTree, 'Mixtapes/2024 Sets')?.name).toBe('2024 Sets');
    expect(findFolderNode(sampleTree, 'Mixtapes/Does Not Exist')).toBeNull();
  });

  it('sorts subfolders by name, track count, and recently added', () => {
    const sets = findFolderNode(sampleTree, 'Mixtapes/2024 Sets')!;
    expect(querySubfolders(sets, '', 'name').map((f) => f.name)).toEqual([
      'Club Edits',
      'Late Night Ambient',
      'Vinyl Rips'
    ]);
    expect(querySubfolders(sets, '', 'tracks').map((f) => f.name)).toEqual([
      'Late Night Ambient',
      'Club Edits',
      'Vinyl Rips'
    ]);
    expect(querySubfolders(sets, '', 'added').map((f) => f.name)).toEqual([
      'Late Night Ambient',
      'Club Edits',
      'Vinyl Rips'
    ]);
  });

  it('searches nested subfolders recursively when query is non-empty', () => {
    const matches = querySubfolders(sampleTree, 'ambient', 'name');
    expect(matches.map((f) => f.path)).toEqual(['Mixtapes/2024 Sets/Late Night Ambient']);
  });

  it('filters folder tracks by title, artist, and album', () => {
    const tracks = [
      track({ id: 1, title: 'Midnight Groove', artist: 'DJ Koze' }),
      track({ id: 2, title: 'Horizon Dub', artist: 'Four Tet' })
    ];
    expect(filterFolderTracks(tracks, 'four tet').map((t) => t.id)).toEqual([2]);
    expect(filterFolderTracks(tracks, 'groove').map((t) => t.id)).toEqual([1]);
    expect(filterFolderTracks(tracks, '').map((t) => t.id)).toEqual([1, 2]);
  });

  it('formats folder metadata, playback sources, and format badges', () => {
    const sets = findFolderNode(sampleTree, 'Mixtapes/2024 Sets')!;
    expect(formatFolderHeaderMeta(sets)).toBe('3 subfolders · 18 tracks · 1 h 14 min');
    expect(formatSubfolderRowMeta(sets.children[0])).toBe('6 tracks · 28 min');
    expect(folderHref('Mixtapes/2024 Sets')).toBe(
      '/library?filter=folders&folder=Mixtapes%2F2024%20Sets'
    );
    expect(folderPlaybackSource(sets)).toEqual({
      label: '2024 Sets',
      href: '/library?filter=folders&folder=Mixtapes%2F2024%20Sets',
      shuffleScope: 'library'
    });
    expect(formatTrackBadge('.flac')).toBe('FLAC');
    expect(formatTrackBadge(null)).toBeNull();
  });
});

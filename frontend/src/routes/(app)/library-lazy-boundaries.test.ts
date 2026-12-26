import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');

const LIBRARY_ENTRY = resolve(SRC_ROOT, 'routes/(app)/library/+page.svelte');
const ARTISTS_ENTRY = resolve(SRC_ROOT, 'routes/(app)/artists/+page.svelte');
const TRACKS_ENTRY = resolve(SRC_ROOT, 'routes/(app)/tracks/+page.svelte');

const LAZY_MODALS = [
  'src/lib/components/file-browser/AlbumTimelineDialog.svelte',
  'src/lib/components/file-browser/ProvenanceSheet.svelte',
  'src/lib/components/file-browser/ShareWithFriendDialog.svelte',
  'src/lib/components/v2/AddToPlaylistSheet.svelte',
  'src/lib/components/v2/ReportDownloadSheet.svelte'
];

function findViolations(graph: Map<string, string[]>, forbidden: string[]): string[] {
  return forbidden.flatMap((mod) => {
    const chain = graph.get(mod);
    return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
  });
}

describe('library route lazy boundaries', () => {
  it('/library keeps LibraryAlbumsGridV2 static and excludes sibling views, drill-ins, and lazy modals', () => {
    const graph = collectStaticGraph(LIBRARY_ENTRY).files;
    expect(graph.has('src/lib/components/v2/LibraryAlbumsGridV2.svelte')).toBe(true);
    expect(graph.has('src/lib/components/v2/YourLibraryV2.svelte')).toBe(true);

    const forbidden = [
      'src/lib/components/file-browser/TrackList.svelte',
      'src/lib/components/v2/LibraryArtistsGridV2.svelte',
      'src/lib/components/v2/ArtistShelvesV2.svelte',
      'src/lib/components/file-browser/AlbumPage.svelte',
      'src/lib/components/v2/LibraryArtistDetailV2.svelte',
      'src/lib/components/v2/ArtistDiscographyV2.svelte',
      'src/lib/components/v2/ArtistActionsV2.svelte',
      ...LAZY_MODALS
    ];
    expect(findViolations(graph, forbidden)).toEqual([]);
  });

  it('/artists keeps LibraryArtistsGridV2 and ArtistShelvesV2 static and excludes sibling views, drill-ins, TrackRowMenu, and lazy modals', () => {
    const graph = collectStaticGraph(ARTISTS_ENTRY).files;
    expect(graph.has('src/lib/components/v2/LibraryArtistsGridV2.svelte')).toBe(true);
    expect(graph.has('src/lib/components/v2/ArtistShelvesV2.svelte')).toBe(true);

    const forbidden = [
      'src/lib/components/file-browser/TrackList.svelte',
      'src/lib/components/v2/LibraryAlbumsGridV2.svelte',
      'src/lib/components/file-browser/AlbumPage.svelte',
      'src/lib/components/v2/LibraryArtistDetailV2.svelte',
      'src/lib/components/v2/ArtistDiscographyV2.svelte',
      'src/lib/components/v2/ArtistActionsV2.svelte',
      'src/lib/components/v2/TrackRowMenu.svelte',
      ...LAZY_MODALS
    ];
    expect(findViolations(graph, forbidden)).toEqual([]);
  });

  it('/tracks keeps TrackList static and excludes sibling views, drill-ins, and lazy modals', () => {
    const graph = collectStaticGraph(TRACKS_ENTRY).files;
    expect(graph.has('src/lib/components/file-browser/TrackList.svelte')).toBe(true);

    const forbidden = [
      'src/lib/components/v2/LibraryAlbumsGridV2.svelte',
      'src/lib/components/v2/LibraryArtistsGridV2.svelte',
      'src/lib/components/v2/ArtistShelvesV2.svelte',
      'src/lib/components/file-browser/AlbumPage.svelte',
      'src/lib/components/v2/LibraryArtistDetailV2.svelte',
      'src/lib/components/v2/ArtistDiscographyV2.svelte',
      'src/lib/components/v2/ArtistActionsV2.svelte',
      ...LAZY_MODALS
    ];
    expect(findViolations(graph, forbidden)).toEqual([]);
  });

  it('AlbumPage and TrackRowMenu keep their interaction-gated modals out of their static graphs', () => {
    const albumGraph = collectStaticGraph(
      resolve(SRC_ROOT, 'lib/components/file-browser/AlbumPage.svelte')
    ).files;
    expect(findViolations(albumGraph, LAZY_MODALS)).toEqual([]);

    const menuGraph = collectStaticGraph(
      resolve(SRC_ROOT, 'lib/components/v2/TrackRowMenu.svelte')
    ).files;
    expect(findViolations(menuGraph, LAZY_MODALS)).toEqual([]);
  });
});

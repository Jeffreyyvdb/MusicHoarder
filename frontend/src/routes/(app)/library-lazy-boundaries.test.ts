import { existsSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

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

const STATIC_IMPORT_RE =
  /(?:^|[\n;])\s*(?:import|export)\s+(?!type\b)(?:[^'"]*?\s+from\s+)?['"]([^'"]+)['"]/g;

function extractScriptText(filePath: string, source: string): string {
  if (!filePath.endsWith('.svelte')) return source;
  const { instance, module } = parse(source, { modern: true });
  const scripts: string[] = [];
  for (const block of [module, instance]) {
    if (!block) continue;
    const { start, end } = block.content as { start?: number; end?: number };
    if (typeof start === 'number' && typeof end === 'number') {
      scripts.push(source.slice(start, end));
    }
  }
  return scripts.join('\n');
}

function stripComments(code: string): string {
  return code.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:\\])\/\/[^\n]*/g, '$1');
}

function resolveImport(fromFile: string, specifier: string): string | null {
  let candidate: string;
  if (specifier.startsWith('#lib/')) {
    candidate = resolve(SRC_ROOT, 'lib', specifier.slice('#lib/'.length));
  } else if (specifier.startsWith('$lib/')) {
    candidate = resolve(SRC_ROOT, 'lib', specifier.slice('$lib/'.length));
  } else if (specifier.startsWith('.')) {
    candidate = resolve(dirname(fromFile), specifier);
  } else {
    return null;
  }

  const attempts = [
    candidate,
    `${candidate}.ts`,
    `${candidate}.js`,
    `${candidate}.svelte`,
    resolve(candidate, 'index.ts'),
    resolve(candidate, 'index.js')
  ];
  for (const path of attempts) {
    if (existsSync(path)) return path;
  }
  return null;
}

/**
 * Walks every static import reachable from `entry` and returns a map of
 * `relativePath -> importChain` so a failing assertion pinpoints the exact static edge.
 */
function collectStaticGraph(entry: string): Map<string, string[]> {
  const chains = new Map<string, string[]>();
  const queue: Array<{ file: string; chain: string[] }> = [
    { file: entry, chain: [relative(FRONTEND_ROOT, entry)] }
  ];

  while (queue.length > 0) {
    const current = queue.shift()!;
    const rel = relative(FRONTEND_ROOT, current.file);
    if (chains.has(rel)) continue;
    chains.set(rel, current.chain);

    const source = readFileSync(current.file, 'utf8');
    const code = stripComments(extractScriptText(current.file, source));
    for (const match of code.matchAll(STATIC_IMPORT_RE)) {
      const target = resolveImport(current.file, match[1]);
      if (!target) continue;
      const targetRel = relative(FRONTEND_ROOT, target);
      if (!chains.has(targetRel)) {
        queue.push({ file: target, chain: [...current.chain, targetRel] });
      }
    }
  }

  return chains;
}

function findViolations(graph: Map<string, string[]>, forbidden: string[]): string[] {
  return forbidden.flatMap((mod) => {
    const chain = graph.get(mod);
    return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
  });
}

describe('library route lazy boundaries', () => {
  it('/library keeps LibraryAlbumsGridV2 static and excludes sibling views, drill-ins, and lazy modals', () => {
    const graph = collectStaticGraph(LIBRARY_ENTRY);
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
    const graph = collectStaticGraph(ARTISTS_ENTRY);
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
    const graph = collectStaticGraph(TRACKS_ENTRY);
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
    );
    expect(findViolations(albumGraph, LAZY_MODALS)).toEqual([]);

    const menuGraph = collectStaticGraph(
      resolve(SRC_ROOT, 'lib/components/v2/TrackRowMenu.svelte')
    );
    expect(findViolations(menuGraph, LAZY_MODALS)).toEqual([]);
  });
});

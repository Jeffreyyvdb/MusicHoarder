// Verifies that the production Vite build keeps `/library`, `/artists`, and `/tracks` split into
// dedicated route graphs and emits drill-ins and interaction-gated modals as separate dynamic
// chunks. Run after `bun run build`.
import { readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { gzipSync } from 'node:zlib';

const frontendRoot = resolve(import.meta.dirname, '..');
const clientDir = join(frontendRoot, '.svelte-kit/output/client');
const manifestPath = join(clientDir, '.vite/manifest.json');
const serverManifestPath = join(frontendRoot, '.svelte-kit/output/server/manifest-full.js');

const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'));
const serverManifest = readFileSync(serverManifestPath, 'utf8');

function locateRouteNodes(routePath) {
  const escaped = routePath.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(
    `id:\\s*"/\\(app\\)${escaped}"[\\s\\S]{0,300}?page:\\s*\\{\\s*layouts:\\s*\\[([^\\]]+)\\],\\s*errors:\\s*\\[[^\\]]+\\],\\s*leaf:\\s*(\\d+)`
  );
  const match = serverManifest.match(re);
  if (!match) {
    throw new Error(`Could not locate route /(app)${routePath} in ${serverManifestPath}`);
  }
  const layouts = match[1]
    .split(',')
    .map((s) => s.trim())
    .filter((s) => /^\d+$/.test(s));
  const leaf = match[2];
  const findNodeKey = (n) => {
    const key = Object.keys(manifest).find((k) => manifest[k]?.file?.includes(`/nodes/${n}.`));
    if (!key) {
      throw new Error(`Could not locate client manifest node ${n} for route ${routePath}`);
    }
    return key;
  };
  return {
    leafKey: findNodeKey(leaf),
    allKeys: [...layouts.map(findNodeKey), findNodeKey(leaf)]
  };
}

function collectStaticGraph(entryKeys) {
  const visited = new Set();
  const queue = [...entryKeys];
  while (queue.length > 0) {
    const key = queue.shift();
    if (visited.has(key) || !manifest[key]) continue;
    visited.add(key);
    for (const imp of manifest[key].imports ?? []) {
      queue.push(imp);
    }
  }
  return visited;
}

function measureGraph(visited) {
  let raw = 0;
  let gzip = 0;
  for (const key of visited) {
    const buf = readFileSync(join(clientDir, manifest[key].file));
    raw += buf.length;
    gzip += gzipSync(buf).length;
  }
  return { raw, gzip };
}

const lazyModals = [
  'AlbumTimelineDialog.svelte',
  'ProvenanceSheet.svelte',
  'ShareWithFriendDialog.svelte',
  'AddToPlaylistSheet.svelte',
  'ReportDownloadSheet.svelte'
];

const expectedDynamicModules = [
  'src/lib/components/file-browser/AlbumPage.svelte',
  'src/lib/components/v2/LibraryArtistDetailV2.svelte',
  'src/lib/components/file-browser/AlbumTimelineDialog.svelte',
  'src/lib/components/file-browser/ProvenanceSheet.svelte',
  'src/lib/components/file-browser/ShareWithFriendDialog.svelte',
  'src/lib/components/v2/AddToPlaylistSheet.svelte',
  'src/lib/components/v2/ReportDownloadSheet.svelte'
];

const routeRules = [
  {
    route: '/library',
    forbidden: [
      'TrackList.svelte',
      'LibraryArtistsGridV2.svelte',
      'ArtistShelvesV2.svelte',
      'AlbumPage.svelte',
      'LibraryArtistDetailV2.svelte',
      'ArtistDiscographyV2.svelte',
      'ArtistActionsV2.svelte',
      ...lazyModals
    ]
  },
  {
    route: '/artists',
    forbidden: [
      'TrackList.svelte',
      'LibraryAlbumsGridV2.svelte',
      'AlbumPage.svelte',
      'LibraryArtistDetailV2.svelte',
      'ArtistDiscographyV2.svelte',
      'ArtistActionsV2.svelte',
      'TrackRowMenu.svelte',
      ...lazyModals
    ]
  },
  {
    route: '/tracks',
    forbidden: [
      'LibraryAlbumsGridV2.svelte',
      'LibraryArtistsGridV2.svelte',
      'ArtistShelvesV2.svelte',
      'AlbumPage.svelte',
      'LibraryArtistDetailV2.svelte',
      'ArtistDiscographyV2.svelte',
      'ArtistActionsV2.svelte',
      ...lazyModals
    ]
  }
];

const errors = [];

for (const mod of expectedDynamicModules) {
  const entry = manifest[mod];
  if (!entry) {
    errors.push(`Expected dynamic chunk missing from manifest: ${mod}`);
  } else if (!entry.isDynamicEntry) {
    errors.push(`Expected manifest entry to be a dynamic entry: ${mod}`);
  }
}

const entryKeys = Object.keys(manifest).filter((k) => manifest[k]?.file?.includes('/entry/'));

for (const { route, forbidden } of routeRules) {
  const { leafKey, allKeys } = locateRouteNodes(route);
  const leafVisited = collectStaticGraph([leafKey]);
  const fullVisited = collectStaticGraph([...allKeys, ...entryKeys]);

  for (const name of forbidden) {
    const hit = [...leafVisited].find((k) => k.includes(name));
    if (hit) {
      errors.push(`Forbidden module re-entered ${route} static graph: ${hit}`);
    }
  }

  const leafSize = measureGraph(leafVisited);
  const fullSize = measureGraph(fullVisited);
  console.log(
    `${route} (${manifest[leafKey].file}): leaf=${leafVisited.size} chunks ${(leafSize.raw / 1024).toFixed(2)} KB raw (${(leafSize.gzip / 1024).toFixed(2)} KB gzip) | full=${fullVisited.size} chunks ${(fullSize.raw / 1024).toFixed(2)} KB raw (${(fullSize.gzip / 1024).toFixed(2)} KB gzip)`
  );
}

if (errors.length > 0) {
  throw new Error(
    `Library bundle manifest check failed:\n${errors.map((e) => `  - ${e}`).join('\n')}`
  );
}

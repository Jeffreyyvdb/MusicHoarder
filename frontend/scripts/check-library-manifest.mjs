// Verifies that the production Vite build keeps `/library`, `/artists`, and `/tracks` split into
// dedicated route graphs and emits drill-ins and interaction-gated modals as separate dynamic
// chunks. Run after `bun run build`.
import { readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

const frontendRoot = resolve(import.meta.dirname, '..');
const clientDir = join(frontendRoot, '.svelte-kit/output/client');
const manifestPath = join(clientDir, '.vite/manifest.json');
const serverManifestPath = join(frontendRoot, '.svelte-kit/output/server/manifest-full.js');

const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'));
const serverManifest = readFileSync(serverManifestPath, 'utf8');

function locateRouteLeaf(routePath) {
  const escaped = routePath.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp(
    `id:\\s*"/\\(app\\)${escaped}"[\\s\\S]{0,300}?page:\\s*\\{\\s*layouts:\\s*\\[([^\\]]+)\\],\\s*errors:\\s*\\[[^\\]]+\\],\\s*leaf:\\s*(\\d+)`
  );
  const match = serverManifest.match(re);
  if (!match) {
    throw new Error(`Could not locate route /(app)${routePath} in ${serverManifestPath}`);
  }
  const leaf = match[2];
  const key = Object.keys(manifest).find((k) => manifest[k]?.file?.includes(`/nodes/${leaf}.`));
  if (!key) {
    throw new Error(`Could not locate client manifest node ${leaf} for route ${routePath}`);
  }
  return key;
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

const expectedDynamicModules = [
  'src/lib/components/file-browser/AlbumPage.svelte',
  'src/lib/components/v2/LibraryArtistDetailV2.svelte',
  'src/lib/components/file-browser/AlbumTimelineDialog.svelte',
  'src/lib/components/file-browser/ProvenanceSheet.svelte',
  'src/lib/components/file-browser/ShareWithFriendDialog.svelte',
  'src/lib/components/v2/AddToPlaylistSheet.svelte',
  'src/lib/components/v2/ReportDownloadSheet.svelte'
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

for (const route of ['/library', '/artists', '/tracks']) {
  const leafVisited = collectStaticGraph([locateRouteLeaf(route)]);
  for (const mod of expectedDynamicModules) {
    if (leafVisited.has(mod)) {
      errors.push(`Expected dynamic module re-entered ${route} static graph: ${mod}`);
    }
  }
}

if (errors.length > 0) {
  throw new Error(
    `Library bundle manifest check failed:\n${errors.map((e) => `  - ${e}`).join('\n')}`
  );
}

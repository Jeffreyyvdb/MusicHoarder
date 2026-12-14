// Verifies that the production Vite build keeps interaction-gated overlays, admin dialogs, and
// WebMCP tools out of the `(app)` layout entry node's static import graph and emits them as
// separate dynamic chunks. Run after `bun run build`.
import { readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { gzipSync } from 'node:zlib';

const frontendRoot = resolve(import.meta.dirname, '..');
const clientDir = join(frontendRoot, '.svelte-kit/output/client');
const manifestPath = join(clientDir, '.vite/manifest.json');

const manifest = JSON.parse(readFileSync(manifestPath, 'utf8'));

// Locate the `(app)` layout SvelteKit node via its generated client-optimized node or dynamic imports.
const layoutEntryKey = Object.keys(manifest).find((k) => manifest[k]?.file?.includes('/nodes/2.'));
if (!layoutEntryKey) {
  throw new Error(`Could not locate (app) layout node (nodes/2) in Vite manifest: ${manifestPath}`);
}

const staticVisited = new Set();
const queue = [layoutEntryKey];
while (queue.length > 0) {
  const key = queue.shift();
  if (staticVisited.has(key) || !manifest[key]) continue;
  staticVisited.add(key);
  for (const imp of manifest[key].imports ?? []) {
    queue.push(imp);
  }
}

const expectedDynamicModules = [
  'src/lib/components/v2/AccountPanel.svelte',
  'src/lib/components/v2/AccountButtonDesktopMenu.svelte',
  'src/lib/components/v2/AppSidebarV2.svelte',
  'src/lib/components/v2/ChangeServerDialogs.svelte',
  'src/lib/components/v2/SongDetailHost.svelte',
  'src/lib/components/MiniPlayer.svelte',
  'src/lib/components/CommandPalette.svelte',
  'src/lib/components/chat/SendToSheet.svelte',
  'src/lib/components/pipeline/ImportPipelineDrawer.svelte',
  'src/lib/components/v2/StorageBreakdownDialog.svelte',
  'src/lib/components/LyricsAutoSyncPrompt.svelte',
  'src/lib/webmcp/install.ts',
  'src/lib/webmcp/admin-tools.ts'
];

const forbiddenInStaticGraph = [
  'AccountPanel.svelte',
  'AccountButtonDesktopMenu.svelte',
  'AppSidebarV2.svelte',
  'ChangeServerDialogs.svelte',
  'SongDetailHost.svelte',
  'MiniPlayer.svelte',
  'DevicePicker.svelte',
  'library-feed.ts',
  'TrackPanel.svelte',
  'VideoWatchTab.svelte',
  'CommandPalette.svelte',
  'SendToSheet.svelte',
  'ImportPipelineDrawer.svelte',
  'StorageBreakdownDialog.svelte',
  'LyricsAutoSyncPrompt.svelte',
  'listen-tools.ts',
  'admin-tools.ts'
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

for (const name of forbiddenInStaticGraph) {
  const hit = [...staticVisited].find((k) => k.includes(name));
  if (hit) {
    errors.push(`Forbidden module re-entered (app) layout static graph: ${hit}`);
  }
}

let rawTotal = 0;
let gzipTotal = 0;
for (const key of staticVisited) {
  const buf = readFileSync(join(clientDir, manifest[key].file));
  rawTotal += buf.length;
  gzipTotal += gzipSync(buf).length;
}
const nodeBuf = readFileSync(join(clientDir, manifest[layoutEntryKey].file));
const nodeGzip = gzipSync(nodeBuf);

console.log(
  `(app) layout node (${manifest[layoutEntryKey].file}): ${(nodeBuf.length / 1024).toFixed(2)} KB raw (${(nodeGzip.length / 1024).toFixed(2)} KB gzip)`
);
console.log(
  `(app) layout static JS graph: ${staticVisited.size} chunks, ${(rawTotal / 1024).toFixed(2)} KB raw (${(gzipTotal / 1024).toFixed(2)} KB gzip)`
);

if (errors.length > 0) {
  throw new Error(
    `Layout bundle manifest check failed:\n${errors.map((e) => `  - ${e}`).join('\n')}`
  );
}

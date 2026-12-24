import { existsSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const LAYOUT_ENTRY = resolve(SRC_ROOT, 'routes/(app)/+layout.svelte');

/**
 * Modules that must stay out of the `(app)` layout's static import graph so initial paint on every
 * authenticated route only downloads shell chrome + active route code.
 */
const FORBIDDEN_STATIC_MODULES = [
  'src/lib/components/v2/AccountPanel.svelte',
  'src/lib/components/v2/AccountButtonDesktopMenu.svelte',
  'src/lib/components/v2/AppSidebarV2.svelte',
  'src/lib/components/v2/ChangeServerDialogs.svelte',
  'src/lib/components/v2/SongDetailHost.svelte',
  'src/lib/components/MiniPlayer.svelte',
  'src/lib/components/playback-sync/DevicePicker.svelte',
  'src/lib/components/file-browser/TrackPanel.svelte',
  'src/lib/components/file-browser/now-playing/VideoWatchTab.svelte',
  'src/lib/components/CommandPalette.svelte',
  'src/lib/components/chat/SendToSheet.svelte',
  'src/lib/components/shares/ShareSheet.svelte',
  'src/lib/components/pipeline/ImportPipelineDrawer.svelte',
  'src/lib/components/v2/StorageBreakdownDialog.svelte',
  'src/lib/components/LyricsAutoSyncPrompt.svelte',
  'src/lib/components/settings/SwitchRow.svelte',
  'src/lib/components/v2/AccountSheet.svelte',
  'src/lib/components/ui/bottom-sheet/index.ts',
  'src/lib/components/ui/dialog/index.ts',
  'src/lib/components/ui/alert-dialog/index.ts',
  'src/lib/components/ui/dropdown-menu/index.ts',
  'src/lib/components/ui/sonner/sonner.svelte',
  'src/lib/components/ui/tooltip/index.ts',
  'src/lib/components/ui/tooltip/index.js',
  'src/lib/components/ui/input/index.ts',
  'src/lib/components/ui/label/index.ts',
  'src/lib/library-feed.ts',
  'src/lib/auth/sign-out.ts',
  'src/lib/auth/switch-account.ts',
  'src/lib/webmcp/listen-tools.ts',
  'src/lib/webmcp/admin-tools.ts'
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
    ...(candidate.endsWith('.js') ? [`${candidate.slice(0, -3)}.ts`] : []),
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

describe('(app) layout lazy boundaries', () => {
  it('keeps interaction-gated overlays, admin dialogs, and WebMCP tools out of the static layout graph', () => {
    const graph = collectStaticGraph(LAYOUT_ENTRY);
    // Sanity check: the traversal should at least reach AppShellV2.
    expect(graph.has('src/lib/components/v2/AppShellV2.svelte')).toBe(true);

    const violations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = graph.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });

  it.each(['overview', 'library', 'tracks', 'playlists/[id]'])(
    'keeps the API facade and the menu and confirm dialogs out of what /%s loads first',
    (route) => {
      const graph = collectStaticGraph(resolve(SRC_ROOT, `routes/(app)/${route}/+page.svelte`));
      const violations = [
        'src/lib/api-client.ts',
        'src/lib/components/ui/row-action-menu/RowActionSheet.svelte',
        'src/lib/components/v2/RemoveDownloadDialog.svelte'
      ].flatMap((mod) => {
        const chain = graph.get(mod);
        return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
      });
      expect(violations).toEqual([]);
    }
  );

  it('keeps admin-tools.ts out of the static graph of webmcp/install.ts', () => {
    const installEntry = resolve(SRC_ROOT, 'lib/webmcp/install.ts');
    const graph = collectStaticGraph(installEntry);
    expect(graph.has('src/lib/webmcp/listen-tools.ts')).toBe(true);
    expect(graph.has('src/lib/webmcp/admin-tools.ts')).toBe(false);
  });

  it('keeps AccountAvatar.svelte lightweight and AccountButton.svelte free of static overlay imports', () => {
    const avatarEntry = resolve(SRC_ROOT, 'lib/components/v2/AccountAvatar.svelte');
    const avatarGraph = collectStaticGraph(avatarEntry);
    expect([...avatarGraph.keys()].sort()).toEqual([
      'src/lib/components/v2/AccountAvatar.svelte',
      'src/lib/utils.ts'
    ]);

    const buttonEntry = resolve(SRC_ROOT, 'lib/components/v2/AccountButton.svelte');
    const buttonGraph = collectStaticGraph(buttonEntry);
    expect(buttonGraph.has('src/lib/components/v2/AccountAvatar.svelte')).toBe(true);
    for (const forbidden of [
      'src/lib/components/v2/AccountPanel.svelte',
      'src/lib/components/v2/AccountButtonDesktopMenu.svelte',
      'src/lib/components/v2/ChangeServerDialogs.svelte',
      'src/lib/components/ui/dialog/index.ts',
      'src/lib/components/ui/alert-dialog/index.ts',
      'src/lib/components/ui/dropdown-menu/index.ts',
      'src/lib/components/ui/input/index.ts',
      'src/lib/components/ui/label/index.ts'
    ]) {
      expect(buttonGraph.has(forbidden), `${forbidden} should not be statically imported`).toBe(
        false
      );
    }
  });
});

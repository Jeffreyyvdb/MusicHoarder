import { existsSync, readFileSync, statSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const SHARE_ENTRY = resolve(SRC_ROOT, 'routes/share/[token]/+page.svelte');

/**
 * Modules that must stay out of `/share/[token]`'s static import graph so anonymous mobile visitors
 * only download the core share layout, cover wash, and audio transport before hydration.
 */
const FORBIDDEN_STATIC_MODULES = [
  'src/lib/api-client.ts',
  'src/lib/stores/songs.svelte.ts',
  'src/lib/components/file-browser/LyricsPanel.svelte',
  'src/lib/components/file-browser/VideoWatchTab.svelte',
  'src/lib/components/file-browser/now-playing/VideoLyricsOverlay.svelte',
  'src/lib/components/file-browser/now-playing/NowPlayingMoreMenuShell.svelte',
  'src/lib/components/file-browser/now-playing/LyricsSubmenu.svelte',
  'src/lib/components/file-browser/now-playing/PlaybackSpeedSubmenu.svelte',
  'src/lib/components/file-browser/now-playing/VideoSubmenu.svelte',
  'src/lib/components/ui/dropdown-menu/index.ts',
  'src/lib/components/ui/toggle-group/index.ts',
  'src/lib/components/v2/VideoBackdropVideo.svelte',
  'src/lib/components/file-browser/SongTransportSpeedMenu.svelte',
  'src/routes/share/[token]/ShareMoreMenuContent.svelte'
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
    if (existsSync(path) && statSync(path).isFile()) return path;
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

describe('/share/[token] lazy boundaries', () => {
  it('excludes api-client.ts, gated views, video backdrop playback, and dropdown/toggle primitives from the static route graph', () => {
    const graph = collectStaticGraph(SHARE_ENTRY);
    // Sanity check: the traversal should reach the core share layout and player store.
    expect(graph.has('src/lib/components/file-browser/now-playing/NowPlayingLayout.svelte')).toBe(
      true
    );
    expect(graph.has('src/lib/stores/player.svelte.ts')).toBe(true);
    expect(graph.has('src/lib/media-urls.ts')).toBe(true);

    const violations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = graph.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });
});

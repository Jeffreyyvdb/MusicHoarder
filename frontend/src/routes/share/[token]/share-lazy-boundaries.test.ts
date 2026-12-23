import { existsSync, readFileSync, statSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import ShareTransport from './ShareTransport.svelte';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const SHARE_ENTRY = resolve(SRC_ROOT, 'routes/share/[token]/+page.svelte');

/**
 * Modules that must stay out of `/share/[token]`'s static import graph so anonymous mobile visitors
 * only download the standalone share shell, cover wash, and audio controller before hydration.
 */
const FORBIDDEN_STATIC_MODULES = [
  'src/lib/api-client.ts',
  'src/lib/stores/songs.svelte.ts',
  'src/lib/stores/player.svelte.ts',
  'src/lib/media-urls.ts',
  'src/lib/utils.ts',
  'src/lib/components/file-browser/now-playing/NowPlayingLayout.svelte',
  'src/lib/components/file-browser/LyricsPanel.svelte',
  'src/lib/components/file-browser/VideoWatchTab.svelte',
  'src/lib/components/file-browser/now-playing/VideoLyricsOverlay.svelte',
  'src/lib/components/file-browser/now-playing/NowPlayingMoreMenuShell.svelte',
  'src/lib/components/file-browser/now-playing/LyricsSubmenu.svelte',
  'src/lib/components/file-browser/now-playing/PlaybackSpeedSubmenu.svelte',
  'src/lib/components/file-browser/now-playing/VideoSubmenu.svelte',
  'src/lib/components/ui/button/index.ts',
  'src/lib/components/ui/scroll-area/index.ts',
  'src/lib/components/ui/dropdown-menu/index.ts',
  'src/lib/components/ui/toggle-group/index.ts',
  'src/lib/components/v2/VideoBackdropVideo.svelte',
  'src/lib/components/file-browser/SongTransportSpeedMenu.svelte',
  'src/routes/share/[token]/ShareMoreMenuContent.svelte',
  'src/routes/share/[token]/ShareHardwareConsole.svelte'
];

const FORBIDDEN_STATIC_SPECIFIERS = ['$app/navigation', 'tailwind-merge', 'tailwind-variants'];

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
 * `relativePath -> importChain` (and bare specifiers encountered) so a failing assertion pinpoints
 * the exact static edge.
 */
function collectStaticGraph(entry: string): {
  modules: Map<string, string[]>;
  specifiers: Map<string, string[]>;
} {
  const modules = new Map<string, string[]>();
  const specifiers = new Map<string, string[]>();
  const queue: Array<{ file: string; chain: string[] }> = [
    { file: entry, chain: [relative(FRONTEND_ROOT, entry)] }
  ];

  while (queue.length > 0) {
    const current = queue.shift()!;
    const rel = relative(FRONTEND_ROOT, current.file);
    if (modules.has(rel)) continue;
    modules.set(rel, current.chain);

    const source = readFileSync(current.file, 'utf8');
    const code = stripComments(extractScriptText(current.file, source));
    for (const match of code.matchAll(STATIC_IMPORT_RE)) {
      const specifier = match[1];
      const target = resolveImport(current.file, specifier);
      if (!target) {
        if (!specifiers.has(specifier)) {
          specifiers.set(specifier, [...current.chain, specifier]);
        }
        continue;
      }
      const targetRel = relative(FRONTEND_ROOT, target);
      if (!modules.has(targetRel)) {
        queue.push({ file: target, chain: [...current.chain, targetRel] });
      }
    }
  }

  return { modules, specifiers };
}

describe('/share/[token] lazy boundaries', () => {
  it('excludes playerStore, NowPlayingLayout, UI primitives, utils, $app/navigation, and gated views from the static route graph', () => {
    const { modules, specifiers } = collectStaticGraph(SHARE_ENTRY);
    // Sanity check: the traversal should reach the standalone share shell and audio controller.
    expect(modules.has('src/routes/share/[token]/ShareNowPlayingShell.svelte')).toBe(true);
    expect(modules.has('src/routes/share/[token]/share-audio-controller.svelte.ts')).toBe(true);
    expect(modules.has('src/lib/share-client.ts')).toBe(true);

    const moduleViolations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = modules.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });
    const specifierViolations = FORBIDDEN_STATIC_SPECIFIERS.flatMap((spec) => {
      const chain = specifiers.get(spec);
      return chain ? [`${spec} <- ${chain.join(' -> ')}`] : [];
    });

    expect([...moduleViolations, ...specifierViolations]).toEqual([]);
  });

  it('aligns ShareTransport speed trigger aria-label with its visible playback rate', () => {
    const shareController = {
      playbackRate: 1.25,
      speedAdjustable: true,
      playbackStatus: 'paused',
      currentTime: 0,
      duration: 180,
      hasPrevious: false,
      hasNext: false,
      shuffleAvailable: false,
      shuffle: false,
      setPlaybackRate: vi.fn(),
      seek: vi.fn()
    };
    const { body } = render(ShareTransport, {
      props: {
        controller: shareController as never,
        isActive: true,
        isPlaying: false,
        fallbackDuration: 180,
        onPlayToggle: () => {}
      }
    });
    const speedButton = body.match(
      /<button\b[^>]*title="Playback speed"[^>]*>([\s\S]*?)<\/button>/
    );
    expect(speedButton).not.toBeNull();
    expect(speedButton![0]).toContain('aria-label="1.25×, Playback speed"');
    expect(speedButton![1].trim()).toBe('1.25×');
  });
});

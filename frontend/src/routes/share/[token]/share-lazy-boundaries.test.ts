import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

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

describe('/share/[token] lazy boundaries', () => {
  it('excludes playerStore, NowPlayingLayout, UI primitives, utils, $app/navigation, and gated views from the static route graph', () => {
    const { files: modules, packages: specifiers } = collectStaticGraph(SHARE_ENTRY);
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
});

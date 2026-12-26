import { existsSync, globSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const LAYOUT_ENTRY = resolve(SRC_ROOT, 'routes/(app)/+layout.svelte');

/**
 * Modules that must stay out of the `(app)` layout's static import graph so initial paint on every
 * authenticated route only downloads shell chrome + active route code.
 */
const FORBIDDEN_STATIC_MODULES = [
  'src/lib/components/v2/AccountPanel.svelte',
  'src/lib/components/v2/AppSidebarV2.svelte',
  'src/lib/components/v2/ChangeServerDialogs.svelte',
  'src/lib/components/v2/SongDetailHost.svelte',
  'src/lib/components/MiniPlayer.svelte',
  'src/lib/components/playback-sync/DevicePicker.svelte',
  'src/lib/components/file-browser/TrackPanel.svelte',
  'src/lib/components/file-browser/VideoWatchTab.svelte',
  'src/lib/components/CommandPalette.svelte',
  'src/lib/components/chat/SendToSheet.svelte',
  'src/lib/components/shares/ShareSheet.svelte',
  'src/lib/components/shares/ShareItemPreviewRow.svelte',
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
  'src/lib/components/ui/input/index.ts',
  'src/lib/components/ui/label/index.ts',
  'src/lib/history.ts',
  'src/lib/library-feed.ts',
  'src/lib/auth/sign-out.ts',
  'src/lib/auth/switch-account.ts',
  'src/lib/webmcp/listen-tools.ts',
  'src/lib/webmcp/admin-tools.ts'
];

describe('(app) layout lazy boundaries', () => {
  it('keeps interaction-gated overlays, admin dialogs, and WebMCP tools out of the static layout graph', () => {
    const graph = collectStaticGraph(LAYOUT_ENTRY).files;
    // Sanity check: the traversal should at least reach AppShellV2.
    expect(graph.has('src/lib/components/v2/AppShellV2.svelte')).toBe(true);

    const missing = FORBIDDEN_STATIC_MODULES.filter((m) => !existsSync(resolve(FRONTEND_ROOT, m)));
    expect(missing, 'listed modules that do not exist').toEqual([]);

    const violations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = graph.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });

  it.each(['overview', 'library', 'tracks', 'playlists/[id]'])(
    'keeps the API facade, Toaster, and the menu and confirm dialogs out of what /%s loads first',
    (route) => {
      const graph = collectStaticGraph(
        resolve(SRC_ROOT, `routes/(app)/${route}/+page.svelte`)
      ).files;
      const violations = [
        'src/lib/api-client.ts',
        'src/lib/components/ui/row-action-menu/RowActionSheet.svelte',
        'src/lib/components/ui/sonner/sonner.svelte',
        'src/lib/components/v2/RemoveDownloadDialog.svelte'
      ].flatMap((mod) => {
        const chain = graph.get(mod);
        return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
      });
      expect(violations).toEqual([]);
    }
  );

  it('keeps sonner.svelte out of every (app) route static graph', () => {
    const appRoutesDir = resolve(SRC_ROOT, 'routes/(app)');
    const pages = globSync('**/+page.svelte', { cwd: appRoutesDir }).sort();
    expect(pages.length).toBeGreaterThan(0);

    const violations = pages.flatMap((page) => {
      const entry = resolve(appRoutesDir, page);
      const chain = collectStaticGraph(entry).files.get(
        'src/lib/components/ui/sonner/sonner.svelte'
      );
      return chain ? [`${relative(SRC_ROOT, entry)} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });

  it('keeps admin-tools.ts out of the static graph of webmcp/install.ts', () => {
    const installEntry = resolve(SRC_ROOT, 'lib/webmcp/install.ts');
    const graph = collectStaticGraph(installEntry).files;
    expect(graph.has('src/lib/webmcp/listen-tools.ts')).toBe(true);
    expect(graph.has('src/lib/webmcp/admin-tools.ts')).toBe(false);
  });
});

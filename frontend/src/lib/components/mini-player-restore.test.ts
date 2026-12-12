import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';

const MINI_PLAYER_PATH = resolve(import.meta.dirname, 'MiniPlayer.svelte');
const COMMAND_PALETTE_PATH = resolve(import.meta.dirname, 'CommandPalette.svelte');
const APP_SHELL_PATH = resolve(import.meta.dirname, 'v2/AppShellV2.svelte');
const APP_CSS_PATH = resolve(import.meta.dirname, '../../app.css');

describe('MiniPlayer restore pill and CommandPalette restore action contracts', () => {
  it('wires both mobile and desktop restore triggers as native buttons calling playerStore.restoreMiniPlayer()', () => {
    const source = readFileSync(MINI_PLAYER_PATH, 'utf8');

    expect(source).toContain('data-mh-mini-restore="compact"');
    expect(source).toContain('data-mh-mini-restore="wide"');
    expect(source).toContain('data-mh-mini-restore-trigger');
    expect(source).toContain('data-mh-mini-restore-toggle');
    expect(source.match(/playerStore\.restoreMiniPlayer\(\)/g)?.length).toBe(2);
    // Preserves existing hide entry points on both mobile long-press menu and desktop close button.
    expect(source.match(/playerStore\.dismissMiniPlayer\(\)/g)?.length).toBe(2);
    expect(source).toContain('aria-label="Hide player"');
  });

  it('hands keyboard focus off via captureFocusHandoff across all four dismiss and restore paths', () => {
    const source = readFileSync(MINI_PLAYER_PATH, 'utf8');

    expect(source).toContain("import { captureFocusHandoff } from '#lib/focus-handoff.ts';");
    expect(source).toContain('captureFocusHandoff(compactRestoreEl)');
    expect(source).toContain('captureFocusHandoff(wideRestoreEl)');
    expect(source).toContain('captureFocusHandoff([barEl, menuContentEl])');
    expect(source).toContain('captureFocusHandoff(wideBarEl)');
    expect(source).toContain('[data-mh-np-opener]:not([tabindex="-1"])');
    expect(source).toContain('button[aria-label="Hide player"]');
    expect(source).toContain('[data-mh-mini-restore="compact"]');
    expect(source).toContain('[data-mh-mini-restore-trigger]');
    expect(source).toContain('if (dismissingFromMenu) {\n              e.preventDefault();');
    expect(source).toContain('blurAfterPointerClick(e);');
  });

  it('CommandPalette exposes a Show player command only when currentSong exists and isMiniPlayerDismissed is true', () => {
    const source = readFileSync(COMMAND_PALETTE_PATH, 'utf8');

    expect(source).toContain(
      'const canRestorePlayer = $derived(\n    Boolean(playerStore.currentSong && playerStore.isMiniPlayerDismissed)\n  );'
    );
    expect(source).toContain('value="action-show-player"');
    expect(source).toContain('onSelect={restorePlayer}');
    expect(source).toContain(
      'function restorePlayer() {\n    dismiss();\n    playerStore.restoreMiniPlayer();\n  }'
    );
    // Ensure the Show player command appears before Recent searches / Go to at the top of the list.
    const showPlayerPos = source.indexOf('value="action-show-player"');
    const recentPos = source.indexOf('heading="Recent searches"');
    expect(showPlayerPos).toBeGreaterThan(-1);
    expect(recentPos).toBeGreaterThan(showPlayerPos);
  });

  it('AppShellV2 emits data-mh-player="minimized" when isMiniPlayerDismissed is true and app.css reserves restore pill clearance', () => {
    const source = readFileSync(APP_SHELL_PATH, 'utf8');
    expect(source).toContain('playerStore.currentSong && !playerStore.isPanelMounted');
    expect(source).toContain(
      "playerStore.isMiniPlayerDismissed\n        ? 'minimized'\n        : '1'"
    );
    expect(source).toContain('data-mh-player={playerState}');

    const css = readFileSync(APP_CSS_PATH, 'utf8');
    expect(css).toMatch(
      /\[data-slot='sidebar-wrapper'\]\[data-mh-player='minimized'\]\s*\{\s*--mh-player-space:\s*52px;/
    );
    expect(css).toMatch(
      /\[data-slot='sidebar-wrapper'\]\[data-mh-player='minimized'\]:not\(\[data-mh-drawer='1'\]\)\s*\{\s*--mh-content-pad:\s*64px;/
    );
  });
});

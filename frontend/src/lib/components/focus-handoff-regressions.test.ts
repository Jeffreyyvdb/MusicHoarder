import { readdirSync, readFileSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const SRC = resolve(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(resolve(SRC, relativePath), 'utf8');
}

const AUDITED_COMPONENTS = [
  'lib/components/file-browser/now-playing/NowPlayingQueue.svelte',
  'lib/components/file-browser/now-playing/QueueRowMenu.svelte',
  'lib/components/v2/PlaylistDetailV2.svelte',
  'lib/components/v2/WishlistV2.svelte',
  'lib/components/settings/PeopleCard.svelte',
  'lib/components/CatalogPreviewBar.svelte',
  'lib/components/VersionUpdateBanner.svelte',
  'lib/components/v2/PlaylistSyncV2.svelte',
  'routes/(app)/spotify/+page.svelte',
  'lib/components/settings/InstallAppCard.svelte',
  'lib/components/v2/PipelineErrorsV2.svelte',
  'lib/components/v2/PlaylistImportSheet.svelte',
  'lib/components/v2/AddTracksSheet.svelte',
  'lib/components/settings/ScrobblingCard.svelte',
  'lib/components/catalog/CatalogAlbumPage.svelte',
  'routes/login/+page.svelte'
];

/**
 * Legacy files with pre-existing `<Button disabled={...}>` containing a spinner (`Loader2`/`Spinner`)
 * without `busy={...}`. New files and migrated flows must not be added here — use `Button`'s `busy`
 * prop so async actions keep keyboard focus while in flight.
 */
const LEGACY_DISABLED_SPINNER_BUTTON_FILES = new Set([
  'lib/components/chat/ChatShareTargetV2.svelte',
  'lib/components/chat/ChatThread.svelte',
  'lib/components/directories/DirectoryTreeRow.svelte',
  'lib/components/file-browser/AlbumPage.svelte',
  'lib/components/file-browser/LyricsPanel.svelte',
  'lib/components/file-browser/now-playing/ManageVideoSheet.svelte',
  'lib/components/file-browser/now-playing/NowPlayingLyrics.svelte',
  'lib/components/pipeline/ImportPipelineDrawer.svelte',
  'lib/components/pipeline/PipelineStageCard.svelte',
  'lib/components/spotify/PlaylistDetailView.svelte',
  'lib/components/v2/ArtistActionsV2.svelte',
  'lib/components/v2/DiscoverV2.svelte',
  'lib/components/v2/EditTrackSheet.svelte',
  'lib/components/v2/FollowingV2.svelte',
  'lib/components/v2/PipelineHomeV2.svelte',
  'lib/components/v2/PlaybackActionBar.svelte',
  'lib/components/v2/PlaylistSyncV2.svelte',
  'lib/components/v2/TrackTimelineV2.svelte',
  'lib/components/v2/WishlistSourcePickerSheet.svelte',
  'lib/components/v2/WishlistV2.svelte',
  'routes/(app)/album-quality/+page.svelte',
  'routes/(app)/grader-trial/+page.svelte',
  'routes/(app)/performance/+page.svelte',
  'routes/(app)/quality/+page.svelte',
  'routes/(app)/spotify/+page.svelte'
]);

function astContainsSpinner(node: unknown): boolean {
  if (Array.isArray(node)) return node.some(astContainsSpinner);
  if (!node || typeof node !== 'object') return false;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Loader2' || record.name === 'Spinner')) {
    return true;
  }
  return Object.entries(record).some(
    ([key, value]) => key !== 'metadata' && key !== 'parent' && astContainsSpinner(value)
  );
}

function findDisabledSpinnerButtons(node: unknown, hits: number[] = []): number[] {
  if (Array.isArray(node)) {
    for (const child of node) findDisabledSpinnerButtons(child, hits);
    return hits;
  }
  if (!node || typeof node !== 'object') return hits;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Button' || record.name === 'PublicButton')) {
    const attrs = (record.attributes ?? []) as Array<{ type?: string; name?: string }>;
    const hasDisabled = attrs.some((a) => a.type === 'Attribute' && a.name === 'disabled');
    const hasBusy = attrs.some((a) => a.type === 'Attribute' && a.name === 'busy');
    if (hasDisabled && !hasBusy && astContainsSpinner(record.fragment)) {
      hits.push(typeof record.start === 'number' ? record.start : 0);
    }
  }
  for (const [key, value] of Object.entries(record)) {
    if (key === 'metadata' || key === 'parent') continue;
    findDisabledSpinnerButtons(value, hits);
  }
  return hits;
}

describe('focus handoff regressions across audited removal and dismissal flows', () => {
  it('suppresses bits-ui close autofocus on destructive removal actions across all four row menus', () => {
    const queueRowMenu = readSrc('lib/components/file-browser/now-playing/QueueRowMenu.svelte');
    expect(queueRowMenu).toContain('function runRemove()');
    expect(queueRowMenu).toContain('suppressAutoFocus = true;\n    onremove();');
    expect(queueRowMenu).toContain("label: 'Remove from queue', icon: Trash2, run: runRemove");

    const playlistDetail = readSrc('lib/components/v2/PlaylistDetailV2.svelte');
    expect(playlistDetail).toContain('handleMenuCloseAutoFocus');
    expect(playlistDetail).toContain(
      'onCloseAutoFocus={(e) => handleMenuCloseAutoFocus(song.id, e)}'
    );
    expect(playlistDetail).toContain('suppressRemoveAutoFocusSongId = song.id;');

    const wishlist = readSrc('lib/components/v2/WishlistV2.svelte');
    expect(wishlist).toContain('handleItemMenuCloseAutoFocus');
    expect(wishlist).toContain(
      'onCloseAutoFocus={(e) => handleItemMenuCloseAutoFocus(item.id, e)}'
    );
    expect(wishlist).toContain('onRemoveItem(item, { fromMenu: true })');

    const people = readSrc('lib/components/settings/PeopleCard.svelte');
    expect(people).toContain('handleInviteMenuCloseAutoFocus');
    expect(people).toContain(
      'onCloseAutoFocus={(e) => handleInviteMenuCloseAutoFocus(invite.id, e)}'
    );
    expect(people).toContain('suppressInviteAutoFocusId = invite.id;');
  });

  it('adopts captureListRemovalHandoff in queue, playlist, wishlist, and people removal flows', () => {
    const queue = readSrc('lib/components/file-browser/now-playing/NowPlayingQueue.svelte');
    expect(queue).toContain('captureListRemovalHandoff');
    expect(queue).toContain('captureFocusHandoff(listEl)');
    expect(queue).toContain('activeMenuContainer()');
    expect(queue).toContain('bind:this={emptyStateEl}');
    expect(queue).toContain('bind:this={nowPlayingHeadingEl}');

    const playlistDetail = readSrc('lib/components/v2/PlaylistDetailV2.svelte');
    expect(playlistDetail).toContain('captureListRemovalHandoff');
    expect(playlistDetail).toContain('activeMenuContainer()');
    expect(playlistDetail).toContain('data-playlist-song-id={song.id}');
    expect(playlistDetail).toContain('bind:this={tracksListEl}');

    const wishlist = readSrc('lib/components/v2/WishlistV2.svelte');
    expect(wishlist).toContain('captureListRemovalHandoff');
    expect(wishlist).toContain('activeMenuContainer()');
    expect(wishlist).toContain('bind:this={emptyStateRef}');

    const people = readSrc('lib/components/settings/PeopleCard.svelte');
    expect(people.match(/captureListRemovalHandoff\(/g)?.length).toBe(2);
    expect(people).toContain('data-grant-revoke={grant.id}');
    expect(people).toContain('data-invite-menu={invite.id}');
    expect(people).toContain('grant-scope-${friend.id}');
    expect(people).toContain("document.getElementById('invite-email')");
  });

  it('adopts captureBannerDismissHandoff across all six inline banners, preview bars, and tip cards', () => {
    const previewBar = readSrc('lib/components/CatalogPreviewBar.svelte');
    expect(previewBar).toContain('captureBannerDismissHandoff');
    expect(previewBar).toContain('fallbackToMain: false');
    expect(previewBar).toContain('[data-slot="command-input"]');

    const versionBanner = readSrc('lib/components/VersionUpdateBanner.svelte');
    expect(versionBanner).toContain('captureBannerDismissHandoff({ containers: bannerEl })');
    expect(versionBanner).toContain('bind:this={bannerEl}');

    const wishlist = readSrc('lib/components/v2/WishlistV2.svelte');
    expect(wishlist.match(/captureBannerDismissHandoff\(/g)?.length).toBe(2);
    expect(wishlist).toContain('fallbackToMain: false');
    expect(wishlist).toContain('dismissPageBanner');
    expect(wishlist).toContain('dismissSheetBanner');

    const playlistSync = readSrc('lib/components/v2/PlaylistSyncV2.svelte');
    expect(playlistSync).toContain('captureBannerDismissHandoff');
    expect(playlistSync).toContain('onclick={dismissBanner}');

    const spotifyPage = readSrc('routes/(app)/spotify/+page.svelte');
    expect(spotifyPage).toContain('captureBannerDismissHandoff');
    expect(spotifyPage).toContain('onclick={dismissOauthBanner}');

    const installApp = readSrc('lib/components/settings/InstallAppCard.svelte');
    expect(installApp).toContain('captureBannerDismissHandoff');
    expect(installApp).toContain('bind:ref={sectionEl}');
    expect(installApp).toContain('sectionEl?.nextElementSibling');
  });

  it('adopts focus-handoff and busy buttons in PipelineErrorsV2, PlaylistImportSheet, AddTracksSheet, ScrobblingCard, CatalogAlbumPage, and login', () => {
    const pipelineErrors = readSrc('lib/components/v2/PipelineErrorsV2.svelte');
    expect(pipelineErrors.match(/captureListRemovalHandoff\(/g)?.length).toBe(2);
    expect(pipelineErrors.match(/captureFocusHandoff\(/g)?.length).toBe(2);
    expect(pipelineErrors).toContain('busy={retryingAll}');
    expect(pipelineErrors).toContain('busy={rebuildingAll}');
    expect(pipelineErrors).toContain('data-failed-retry={item.id}');
    expect(pipelineErrors).toContain('data-quarantined-rebuild={item.id}');
    expect(pipelineErrors).toContain('bind:this={emptyStateEl}');
    expect(pipelineErrors).not.toContain('disabled={loading || retryingAll');
    expect(pipelineErrors).not.toContain('disabled={loading || rebuildingAll');

    const importSheet = readSrc('lib/components/v2/PlaylistImportSheet.svelte');
    expect(importSheet).toContain('captureFocusHandoff([sheetBodyEl, fileInput])');
    expect(importSheet).toContain('bind:this={selectFileBtn}');
    expect(importSheet).toContain('bind:this={nameInput}');
    expect(importSheet).toContain('handoff.moveAfterTick(');
    expect(importSheet).not.toContain('MAIN_CONTENT_SELECTOR');

    const addTracks = readSrc('lib/components/v2/AddTracksSheet.svelte');
    expect(addTracks.match(/captureBannerDismissHandoff\(/g)?.length).toBe(2);
    expect(addTracks.match(/fallbackToMain:\s*false/g)?.length).toBe(2);
    expect(addTracks).toContain('bind:this={selectionBarEl}');
    expect(addTracks).toContain('bind:this={emptySearchEl}');
    expect(addTracks).toContain('fallbacks: [() => searchInput]');

    const scrobbling = readSrc('lib/components/settings/ScrobblingCard.svelte');
    expect(scrobbling.match(/captureFocusHandoff\(/g)?.length).toBe(2);
    expect(scrobbling).toContain('busy={lastFmBusy}');
    expect(scrobbling).toContain('busy={lbDisconnecting}');
    expect(scrobbling).toContain('bind:ref={lastFmConnectBtn}');
    expect(scrobbling).toContain('bind:this={lastFmRowEl}');
    expect(scrobbling).toContain("document.getElementById('lb-user-token')");
    expect(scrobbling).toContain("document.getElementById('lb-server-url')");

    const catalogAlbum = readSrc('lib/components/catalog/CatalogAlbumPage.svelte');
    expect(catalogAlbum).toContain('captureFocusHandoff(getButtonEl)');
    expect(catalogAlbum).toContain('busy={getting}');
    expect(catalogAlbum).not.toContain('disabled={getting}');
    expect(catalogAlbum).toContain('bind:this={askedStatusEl}');
    expect(catalogAlbum).toContain('tabindex="-1"');
    expect(catalogAlbum).toContain('bind:this={playbackBarEl}');

    const loginPage = readSrc('routes/login/+page.svelte');
    expect(loginPage).toContain('captureFocusHandoff(setupFormEl)');
    expect(loginPage).toContain('bind:this={setupFormEl}');
    expect(loginPage).toContain("document.getElementById('login-email')");
    expect(loginPage).toContain('bind:ref={passkeyButtonEl}');
    expect(loginPage).toContain('bind:this={resultAlertEl}');
  });

  it('never introduces positive tabindex values (WCAG 2.2 Failure F44) in any audited component', () => {
    for (const file of AUDITED_COMPONENTS) {
      const source = readSrc(file);
      expect(source, `${file} must not contain positive tabindex`).not.toMatch(
        /tabindex\s*=\s*(?:"[1-9]\d*"|'[1-9]\d*'|\{[1-9]\d*\})/i
      );
    }
  });

  it('prevents new Button/PublicButton async spinner controls from using native disabled without busy', () => {
    const unexpected: string[] = [];
    for (const entry of readdirSync(SRC, { recursive: true })) {
      const rel = String(entry).replaceAll('\\', '/');
      if (!rel.endsWith('.svelte')) continue;
      const source = readSrc(rel);
      if (!source.includes('Button') || !source.includes('disabled')) continue;
      const ast = parse(source, { modern: true });
      const hits = findDisabledSpinnerButtons(ast.fragment);
      if (hits.length > 0 && !LEGACY_DISABLED_SPINNER_BUTTON_FILES.has(rel)) {
        unexpected.push(`${relative(SRC, resolve(SRC, rel))} (${hits.length})`);
      }
    }
    expect(
      unexpected,
      'Use Button/PublicButton `busy={...}` instead of native `disabled` while an async spinner runs'
    ).toEqual([]);
  });
});

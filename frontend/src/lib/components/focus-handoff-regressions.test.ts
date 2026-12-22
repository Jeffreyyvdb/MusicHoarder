import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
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
  'lib/components/settings/InstallAppCard.svelte'
];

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

  it('never introduces positive tabindex values (WCAG 2.2 Failure F44) in any audited component', () => {
    for (const file of AUDITED_COMPONENTS) {
      const source = readSrc(file);
      expect(source, `${file} must not contain positive tabindex`).not.toMatch(
        /tabindex\s*=\s*(?:"[1-9]\d*"|'[1-9]\d*'|\{[1-9]\d*\})/i
      );
    }
  });
});

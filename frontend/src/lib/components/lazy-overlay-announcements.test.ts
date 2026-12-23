import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet, type Component } from 'svelte';
import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import LazyOverlay from '#lib/components/LazyOverlay.svelte';
import {
  announceLazyOverlayError,
  announceLazyOverlayLoading
} from '#lib/components/lazy-overlay-announce.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

describe('LazyOverlay opt-in announcements', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
  });

  it('announces loading politely and errors assertively when opt-in messages are provided', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');

    expect(announceLazyOverlayLoading('Loading album…', 'library-album-loading')).toBe(true);
    expect(spy).toHaveBeenLastCalledWith('Loading album…', {
      politeness: 'polite',
      channel: 'library-album-loading'
    });
    expect(liveAnnouncer.politeMessage).toBe('Loading album…');

    expect(announceLazyOverlayError('Couldn’t load this song.', 'song-detail-catalog-error')).toBe(
      true
    );
    expect(spy).toHaveBeenLastCalledWith('Couldn’t load this song.', {
      politeness: 'assertive',
      channel: 'song-detail-catalog-error'
    });
    expect(liveAnnouncer.assertiveMessage).toBe('Couldn’t load this song.');
  });

  it('stays silent when announcement props are omitted, null, or blank', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');

    expect(announceLazyOverlayLoading(undefined, 'silent-channel')).toBe(false);
    expect(announceLazyOverlayLoading(null, 'silent-channel')).toBe(false);
    expect(announceLazyOverlayLoading('   ', 'silent-channel')).toBe(false);
    expect(announceLazyOverlayError(undefined, 'silent-channel')).toBe(false);
    expect(announceLazyOverlayError(null, 'silent-channel')).toBe(false);
    expect(announceLazyOverlayError('   ', 'silent-channel')).toBe(false);

    expect(liveAnnouncer.politeMessage).toBe('');
    expect(liveAnnouncer.assertiveMessage).toBe('');
    // Blank strings still return false from liveAnnouncer, while undefined/null skip announce entirely.
    expect(spy).toHaveBeenCalledTimes(2);
  });

  it('renders LazyOverlay fallback without emitting announcements when announcement props are omitted', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    const fallback = createRawSnippet(() => ({
      render: () => '<button type="button">Account</button>'
    }));

    const { body } = render(LazyOverlay as unknown as Component<Record<string, unknown>>, {
      props: {
        active: true,
        load: () => new Promise(() => {}),
        fallback
      }
    });

    expect(body).toContain('<button type="button">Account</button>');
    expect(body).not.toContain('role="status"');
    expect(body).not.toContain('role="alert"');
    expect(spy).not.toHaveBeenCalled();
  });

  it('wires LazyOverlay.svelte to opt-in loadingAnnouncement, errorAnnouncement, and announceChannel props', () => {
    const src = readSrc('lib/components/LazyOverlay.svelte');
    expect(src).toContain('loadingAnnouncement?: string | null;');
    expect(src).toContain('errorAnnouncement?: string | null;');
    expect(src).toContain('announceChannel?: string;');
    expect(src).toContain('announceLazyOverlayLoading(loadingAnnouncement, announceChannel);');
    expect(src).toContain('announceLazyOverlayError(errorAnnouncement, announceChannel);');
  });

  it('keeps non-status LazyOverlay placeholders silent in AccountButton and AppShellV2', () => {
    const accountButton = readSrc('lib/components/v2/AccountButton.svelte');
    const desktopMenuOverlay = accountButton.slice(
      accountButton.indexOf('AccountButtonDesktopMenu.svelte') - 120,
      accountButton.indexOf(
        '</LazyOverlay>',
        accountButton.indexOf('AccountButtonDesktopMenu.svelte')
      )
    );
    expect(desktopMenuOverlay).toContain('aria-haspopup="menu"');
    expect(desktopMenuOverlay).not.toContain('role="status"');
    expect(desktopMenuOverlay).not.toContain('loadingAnnouncement');
    expect(desktopMenuOverlay).not.toContain('errorAnnouncement');

    const appShell = readSrc('lib/components/v2/AppShellV2.svelte');
    const sidebarOverlay = appShell.slice(
      appShell.indexOf('AppSidebarV2.svelte') - 120,
      appShell.indexOf('</LazyOverlay>', appShell.indexOf('AppSidebarV2.svelte'))
    );
    expect(sidebarOverlay).toContain('aria-hidden="true"');
    expect(sidebarOverlay).toContain('data-slot="sidebar-gap"');
    expect(sidebarOverlay).not.toContain('role="status"');
    expect(sidebarOverlay).not.toContain('loadingAnnouncement');
    expect(sidebarOverlay).not.toContain('errorAnnouncement');
  });
});

describe('Migrated lazy overlays and async status views', () => {
  it('migrates all four lazy tabs in TrackPanel.svelte to SheetStatusNotice and LoadErrorState without duplicate announcements', () => {
    const src = readSrc('lib/components/file-browser/TrackPanel.svelte');
    expect(src).toContain('<SheetStatusNotice');
    expect(src).toContain('<LoadErrorState');
    expect(src).toContain("'track-panel-lyrics-loading'");
    expect(src).toContain("'track-panel-lyrics-error'");
    expect(src).toContain("'track-panel-video-loading'");
    expect(src).toContain("'track-panel-video-error'");
    expect(src).toContain("'track-panel-queue-loading'");
    expect(src).toContain("'track-panel-queue-error'");
    expect(src).toContain("'track-panel-info-loading'");
    expect(src).toContain("'track-panel-info-error'");
    expect(src).not.toContain('loadingAnnouncement=');
    expect(src).not.toContain('errorAnnouncement=');
  });

  it('migrates all loading, error, and timeout branches in SongDetailHost.svelte and keeps decorative spinners hidden', () => {
    const src = readSrc('lib/components/v2/SongDetailHost.svelte');
    expect(src).toContain('errorAnnouncement="Couldn’t load this song."');
    expect(src).toContain('announceChannel="song-detail-catalog-error"');
    expect(src).toContain('<SheetStatusNotice');
    expect(src).toContain('announceChannel="song-detail-loading"');
    expect(src).toContain("channel: 'song-detail-error'");
    expect(src).toContain("politeness: 'assertive'");
    expect(src.match(/role="alert"\s+aria-live="off"/g)?.length).toBe(3);
    // Decorative Loader2 icons are rendered via SheetStatusNotice with aria-hidden="true".
    expect(src).not.toContain('<Loader2');
  });

  it('announces lyrics and video loaders and error branches in share/[token]/+page.svelte without pulling in UI primitives', () => {
    const src = readSrc('routes/share/[token]/+page.svelte');
    expect(src).toContain('loadingAnnouncement="Loading lyrics…"');
    expect(src).toContain('errorAnnouncement="Couldn’t load lyrics."');
    expect(src).toContain('announceChannel="share-lyrics"');
    expect(src).toContain('loadingAnnouncement="Loading video…"');
    expect(src).toContain('errorAnnouncement="Couldn’t load video player."');
    expect(src).toContain('announceChannel="share-video"');
    expect(src).toContain("channel: 'share-lyrics-load'");
    expect(src).toContain("channel: 'share-lyrics-error'");
    expect(src.match(/role="status"\s+aria-live="off"/g)?.length).toBe(3);
    expect(src.match(/role="alert"\s+aria-live="off"/g)?.length).toBe(3);
    // Keep /share/[token] decoupled from SheetStatusNotice/LoadErrorState (which import ui/button and utils.ts).
    expect(src).not.toContain('<SheetStatusNotice');
    expect(src).not.toContain('<LoadErrorState');
  });

  it('adds opt-in loadingAnnouncement and role="status" to LibraryAlbumsViewV2 without duplicating LoadErrorState errors', () => {
    const src = readSrc('lib/components/v2/LibraryAlbumsViewV2.svelte');
    expect(src).toContain('loadingAnnouncement="Loading album…"');
    expect(src).toContain('announceChannel="library-album-loading"');
    expect(src).toContain('loadingAnnouncement="Loading artist…"');
    expect(src).toContain('announceChannel="library-artist-loading"');
    expect(src).not.toContain('errorAnnouncement=');
    expect(src.match(/role="status"\s+aria-live="off"/g)?.length).toBe(2);
  });

  it('migrates quality/+page.svelte and directories/+page.svelte loaders to SheetStatusNotice', () => {
    const quality = readSrc('routes/(app)/quality/+page.svelte');
    expect(quality).toContain('<SheetStatusNotice');
    expect(quality).toContain('message="Loading quality rollups…"');
    expect(quality).toContain('announceChannel="quality-rollups-loading"');

    const directories = readSrc('routes/(app)/directories/+page.svelte');
    expect(directories).toContain('<SheetStatusNotice');
    expect(directories).toContain('message="Loading directory tree…"');
    expect(directories).toContain('announceChannel="directories-tree-loading"');
  });

  it('updates performance/+page.svelte, StorageBreakdownDialog.svelte, and AccountPanel.svelte inline status and alert states', () => {
    const perf = readSrc('routes/(app)/performance/+page.svelte');
    expect(perf).toContain('role="alert"');
    expect(perf).toContain('role="status"');
    expect(perf).toContain('aria-live="off"');
    expect(perf).toContain("channel: 'performance-detail-loading'");
    expect(perf).toContain("channel: 'performance-detail-error'");

    const storage = readSrc('lib/components/v2/StorageBreakdownDialog.svelte');
    expect(storage).toContain("channel: 'storage-breakdown-status'");
    expect(storage).toContain("channel: 'storage-breakdown-error'");
    expect(storage).toContain("channel: 'storage-breakdown-empty'");
    expect(storage.match(/role="status"\s+aria-live="off"/g)?.length).toBe(2);
    expect(storage.match(/role="alert"\s+aria-live="off"/g)?.length).toBe(1);

    const accountPanel = readSrc('lib/components/v2/AccountPanel.svelte');
    expect(accountPanel).toContain("channel: 'account-panel-loading'");
    expect(accountPanel).toContain("channel: 'account-panel-error'");
    expect(accountPanel.match(/role="status"\s+aria-live="off"/g)?.length).toBe(2);
    expect(accountPanel.match(/role="alert"\s+aria-live="off"/g)?.length).toBe(2);
  });

  it('wires invite/[token]/+page.svelte retryInviteLoad to runInviteRetry and hides decorative icons', () => {
    const invite = readSrc('routes/invite/[token]/+page.svelte');
    expect(invite).toContain('runInviteRetry(');
    expect(invite).toContain(
      '<Loader2 class="size-5 animate-spin md:size-4" aria-hidden="true" />'
    );
    expect(invite).toContain('<RotateCw class="size-5 md:size-4" aria-hidden="true" />');
  });
});

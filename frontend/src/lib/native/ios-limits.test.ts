import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { canRequestMusic } from '#lib/auth/capabilities.ts';
import type { SessionUser } from '#lib/auth/session-types.ts';
import { visibleSections } from '#lib/components/settings/sections.ts';
import { emptyLibraryState, emptyListeningState } from '#lib/library/empty-library-actions.ts';
import { overviewFilterEmptyState } from '#lib/library/overview-filters.ts';
import { isPathAllowedFor, navGroupsFor, tabFor, tabsFor } from '#lib/nav.ts';
import { parseSnapshotQueue } from '#lib/player-snapshot.ts';

type Account = Pick<SessionUser, 'role' | 'isAdmin' | 'capabilities'>;

const ADMIN: Account = { role: 'Admin', isAdmin: true, capabilities: ['DownloadMusic'] };
const REQUESTER: Account = { role: 'Member', isAdmin: false, capabilities: ['DownloadMusic'] };
const MEMBER: Account = { role: 'Member', isAdmin: false, capabilities: [] };
const DEMO: Account = { role: 'Demo', isAdmin: false, capabilities: [] };
const ACCOUNTS: [string, Account][] = [
  ['an admin', ADMIN],
  ['a member who may request music', REQUESTER],
  ['a member', MEMBER],
  ['the demo', DEMO]
];

const MUSIC_SOURCE_PAGES = [
  '/add',
  '/discover',
  '/spotify',
  '/following',
  '/wishlist',
  '/catalog/album/302127',
  '/catalog/artist/27',
  '/playlist-sync',
  '/reports'
];

function runIn(platform: 'ios' | 'android' | 'browser') {
  vi.stubGlobal('window', {
    Capacitor:
      platform === 'browser'
        ? undefined
        : { isNativePlatform: () => true, getPlatform: () => platform }
  });
}

const navIds = (user: Account) => navGroupsFor(user).flatMap((g) => g.items.map((i) => i.id));
const sectionIds = (user: Account) => visibleSections(user, true).map((s) => s.id);

afterEach(() => vi.unstubAllGlobals());

describe.each(ACCOUNTS)('the iOS app, for %s', (_name, user) => {
  beforeEach(() => runIn('ios'));

  it('refuses every page about getting music, opened directly', () => {
    for (const path of MUSIC_SOURCE_PAGES) expect(isPathAllowedFor(path, user), path).toBe(false);
  });

  it('links to none of them from the nav or the tab bar', () => {
    const hrefs = navGroupsFor(user).flatMap((g) => [g.hub, ...g.items.map((i) => i.href)]);
    for (const href of [...hrefs, ...tabsFor(user).map((t) => t.root)])
      expect(isPathAllowedFor(href.split('?')[0], user), href).toBe(true);
    expect(navGroupsFor(user).some((g) => g.id === 'add')).toBe(false);
    expect(tabsFor(user).map((t) => t.id)).not.toContain('discover');
    expect(tabFor(new URL('http://x/discover'), user)?.id).not.toBe('discover');
  });

  it('has no Chats: no page, link or tab, opened directly or shared into', () => {
    for (const path of ['/chats', '/chats/7', '/chats/share'])
      expect(isPathAllowedFor(path, user), path).toBe(false);
    expect(navIds(user)).not.toContain('messages');
    expect(tabsFor(user).map((t) => t.id)).not.toContain('chats');
  });

  it('may not request music', () => {
    expect(canRequestMusic(user)).toBe(false);
  });

  it('has no Sources or Providers settings, and keeps Downloads for music on the phone', () => {
    expect(sectionIds(user)).not.toContain('sources');
    expect(sectionIds(user)).not.toContain('providers');
    expect(sectionIds(user)).toContain('downloads');
  });

  it('keeps the library, its playlists and the offline copies', () => {
    for (const path of [
      '/overview',
      '/library',
      '/tracks',
      '/playlists/7',
      '/downloads',
      '/track/4'
    ])
      expect(isPathAllowedFor(path, user), path).toBe(true);
  });

  it('offers no way to add music on an empty library', () => {
    const addsMusic = () => {};
    const handlers = {
      onScan: () => {},
      onFindMusic: addsMusic,
      onImportList: addsMusic,
      onAddFromLink: addsMusic
    };
    const states = [
      emptyLibraryState(user, 'overview', handlers),
      emptyLibraryState(user, 'stats', handlers),
      emptyLibraryState(user, 'directories', handlers),
      emptyListeningState(user, false, handlers),
      emptyListeningState(user, true, handlers),
      overviewFilterEmptyState('recents', user, { ...handlers, onShowAll: () => {} }),
      overviewFilterEmptyState('discover', user, { ...handlers, onShowAll: () => {} })
    ];
    for (const state of states) {
      expect(state.hint).not.toMatch(/link to request|Spotify|from a link|Browse Discover/);
      const actions: { href?: string; onclick?: () => void }[] = [
        state.action,
        ...state.secondaryActions
      ];
      for (const action of actions) {
        expect(action.onclick).not.toBe(addsMusic);
        if (action.href) expect(isPathAllowedFor(action.href.split('?')[0], user)).toBe(true);
      }
    }
  });
});

describe.each(['android', 'browser'] as const)('%s', (platform) => {
  it('keeps every page, tab and settings section', () => {
    runIn(platform);
    for (const path of [...MUSIC_SOURCE_PAGES, '/chats', '/chats/7'])
      expect(isPathAllowedFor(path, ADMIN), path).toBe(true);
    expect(navIds(ADMIN)).toEqual(expect.arrayContaining(['discover', 'wishlist', 'reports']));
    expect(tabsFor(ADMIN).map((t) => t.id)).toEqual(expect.arrayContaining(['discover', 'chats']));
    expect(tabsFor(MEMBER).map((t) => t.id)).toContain('chats');
    expect(sectionIds(ADMIN)).toEqual(expect.arrayContaining(['sources', 'providers']));
    expect(canRequestMusic(REQUESTER)).toBe(true);
  });
});

describe('a queue saved with a catalog song in it', () => {
  const catalogSong = {
    id: -3135556,
    title: 'T',
    artist: 'A',
    streamUrl: '/api/mh/api/catalog/full/3135556',
    catalogId: '3135556'
  };
  const saved = JSON.stringify({ id: 'q1', songs: [catalogSong] });

  it('comes back in a browser and not in the iOS app', () => {
    runIn('browser');
    expect(parseSnapshotQueue(saved)?.songs).toEqual([catalogSong]);
    runIn('ios');
    expect(parseSnapshotQueue(saved)).toBeNull();
  });
});

/**
 * Calls that make the server get music or video from another service. A component that makes one has
 * to be on a page the iOS app refuses, or ask before it offers the control.
 */
const GETS_MUSIC =
  /\b(acquireArtistReleases|acquireCanonicalTrack|addWishlistSource|fetchSongVideo|fetchYouTubeCookies|followArtist|getSongVideoCandidates|importTrack|requestUpgrade|resolveCatalogFullSong|resolveImportUrl|retryFailedWishlistItems|retryWishlistItem|searchCatalog|subscribePlaylist|subscribeToResolvedPlaylist|triggerWishlistDownload)\b/;

/** Files that make one without asking, each with the reason it cannot be reached in the iOS app. */
const UNREACHABLE: Record<string, string> = {
  'lib/api-client.ts': 'defines the calls',
  'lib/catalog-adds.svelte.ts': 'used by the catalog pages and palette results',
  'lib/catalog-preview.svelte.ts': 'previews are off in the app shell (previewAvailable)',
  'lib/components/CatalogPaletteResults.svelte': 'mounted only when canRequestMusic',
  'lib/components/catalog/CatalogAlbumPage.svelte': '/catalog',
  'lib/components/file-browser/now-playing/song-video.svelte.ts':
    'its callers, TrackPanel and ManageVideoSheet, ask',
  'lib/components/settings/YouTubeCookiesCard.svelte': 'Settings → Sources',
  'lib/components/v2/AddFromUrlDialog.svelte': 'mounted only when canRequestMusic',
  'lib/components/v2/DiscoverV2.svelte': '/discover',
  'lib/components/v2/FollowingV2.svelte': '/following',
  'lib/components/v2/PlaylistSyncV2.svelte': '/playlist-sync',
  'lib/components/v2/WishlistSourcePickerSheet.svelte': '/wishlist',
  'lib/components/v2/add-from-url-controller.ts': 'used by AddFromUrlDialog',
  'lib/stores/artist-page.svelte.ts': 'loaded only when canRequestMusic',
  'lib/stores/artist-shelves.svelte.ts': 'mounted only when canRequestMusic',
  'lib/stores/player.svelte.ts': 'only for catalog songs, which the iOS app never queues',
  'routes/(app)/spotify/+page.svelte': '/spotify'
};

describe('a new way to get music', () => {
  const src = join(import.meta.dirname, '../..');
  const files = readdirSync(src, { recursive: true, encoding: 'utf8' })
    .filter((f) => /\.(svelte|ts)$/.test(f) && !f.endsWith('.test.ts'))
    .map((f) => relative(src, join(src, f)).replaceAll('\\', '/'));

  it('asks offersMusicSources() or canRequestMusic(), or sits on a page the iOS app refuses', () => {
    const unguarded = files.filter((file) => {
      const text = readFileSync(join(src, file), 'utf8');
      return GETS_MUSIC.test(text) && !/offersMusicSources\(|canRequestMusic\(/.test(text);
    });
    // A file missing from UNREACHABLE offers it in the iOS app too, which App Review guideline 5.2.3
    // does not allow: ask offersMusicSources() there, or add the file with the reason it is unreachable.
    expect(unguarded.sort()).toEqual(Object.keys(UNREACHABLE).sort());
  });
});

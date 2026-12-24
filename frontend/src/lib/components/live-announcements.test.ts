import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import LiveAnnouncer from './LiveAnnouncer.svelte';
import VideoOsd from './file-browser/VideoOsd.svelte';
import { Root as AlertRoot } from './ui/alert/index.ts';
import { EmptyState } from './ui/empty-state/index.ts';
import { SheetStatusNotice } from './ui/sheet-status-notice/index.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  albumGradeAnnouncement,
  albumProviderMatchAnnouncement,
  historySummaryAnnouncement,
  incomingChatAnnouncement,
  libraryOfflineAnnouncement,
  musicVideoAuditAnnouncement,
  offlineDownloadsAnnouncement,
  peoplePickerStatusAnnouncement,
  pipelineActivityFailureAnnouncement,
  pipelineActivityMilestoneAnnouncement,
  pipelineStateAnnouncement,
  playlistCustomOrderAnnouncement,
  playlistImportPreviewAnnouncement,
  qualityGradingErrorAnnouncement,
  qualityListAnnouncement,
  quoteJumpAnnouncement,
  trackSortAnnouncement,
  versionUpdateAnnouncement,
  videoClipEndedAnnouncement,
  videoSkipAnnouncement,
  videoVolumeAnnouncement,
  wishlistFilterAnnouncement,
  wishlistLoadMoreAnnouncement
} from '#lib/announcements.ts';
import { playbackTransferAnnouncement } from '#lib/playback-sync/session.ts';
import type { ApiOverviewActivity, ChatMessage } from '#lib/api-client.ts';
import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('$app/env/public', () => ({
  PUBLIC_LOOPING_URL: ''
}));

vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/discover'),
    data: { user: { id: 'u1', role: 'Admin', email: 'admin@example.com' } }
  }
}));

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));

const { default: PageToolbarV2 } = await import('./v2/PageToolbarV2.svelte');
const { default: PeoplePicker } = await import('./chat/PeoplePicker.svelte');
const { default: PipelineErrorsV2 } = await import('./v2/PipelineErrorsV2.svelte');
const { default: ScrobblingCard } = await import('./settings/ScrobblingCard.svelte');

describe('LiveAnnouncer component', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  it('mounts persistent empty polite (role=status) and assertive (role=alert) sr-only regions', () => {
    const { body } = render(LiveAnnouncer);
    expect(body).toContain('role="status"');
    expect(body).toContain('aria-live="polite"');
    expect(body).toContain('aria-atomic="true"');
    expect(body).toContain('role="alert"');
    expect(body).toContain('aria-live="assertive"');
    expect(body).toContain('class="sr-only"');
  });

  it('renders announced polite and assertive messages into their respective regions', () => {
    liveAnnouncer.announce('MusicHoarder 2.1.0 is available.', { politeness: 'polite' });
    liveAnnouncer.announce('Library source directory unreachable.', { politeness: 'assertive' });

    const { body } = render(LiveAnnouncer);
    expect(body).toMatch(
      /role="status"[^>]*aria-live="polite"[^>]*>[\s\S]*MusicHoarder 2\.1\.0 is available\./
    );
    expect(body).toMatch(
      /role="alert"[^>]*aria-live="assertive"[^>]*>[\s\S]*Library source directory unreachable\./
    );
  });
});

describe('Alert component role alignment', () => {
  it('defaults to role="alert" when role is omitted', () => {
    const { body } = render(AlertRoot, { props: { variant: 'destructive' } });
    expect(body).toContain('role="alert"');
  });

  it('supports role="status" for polite status alerts', () => {
    const { body } = render(AlertRoot, { props: { role: 'status' } });
    expect(body).toContain('role="status"');
    expect(body).not.toContain('role="alert"');
  });

  it('omits the role attribute when role={undefined} is explicitly passed', () => {
    const { body } = render(AlertRoot, { props: { role: undefined } });
    expect(body).not.toContain('role="alert"');
    expect(body).not.toContain('role="status"');
  });

  it('strips conflicting aria-live="polite" when role="alert" is active', () => {
    const { body } = render(AlertRoot, { props: { 'aria-live': 'polite' } });
    expect(body).toContain('role="alert"');
    expect(body).not.toContain('aria-live="polite"');
  });
});

describe('PageToolbarV2 status region', () => {
  it('renders filtered match counts visually without a competing role="status" live region', () => {
    const { body } = render(PageToolbarV2, {
      props: {
        title: 'Tracks',
        matches: { shown: 3, total: 10 }
      }
    });
    expect(body).toContain('3 of 10');
    expect(body).not.toContain('role="status"');
  });

  it('omits role="status" when matches are unfiltered so liveAnnouncer is the single polite live region', () => {
    const { body } = render(PageToolbarV2, {
      props: {
        title: 'Discover',
        matches: { shown: 10, total: 10 }
      }
    });
    expect(body).not.toContain('role="status"');
  });
});

describe('Global banners and announcement copy helpers', () => {
  const componentDir = resolve(import.meta.dirname);

  it('removes conditionally mounted aria-live attributes from global banners and omits role="alert"+aria-live="polite"', () => {
    const offlineSrc = readFileSync(resolve(componentDir, 'LibraryOfflineBanner.svelte'), 'utf8');
    const updateSrc = readFileSync(resolve(componentDir, 'VersionUpdateBanner.svelte'), 'utf8');
    const gradingSrc = readFileSync(
      resolve(componentDir, 'QualityGradingErrorBanner.svelte'),
      'utf8'
    );

    expect(offlineSrc).not.toContain('aria-live=');
    expect(updateSrc).not.toContain('aria-live=');
    expect(gradingSrc).not.toContain('aria-live=');
    expect(gradingSrc).toContain('role={undefined}');
  });

  it('produces concise banner prose free of button or link labels', () => {
    const offline = libraryOfflineAnnouncement('source');
    expect(offline).toContain('Library source directory unreachable');

    const credits = qualityGradingErrorAnnouncement({ code: 'out_of_credits', message: '402' });
    expect(credits).toContain('AI quality grading is paused');
    expect(credits).not.toContain('http');

    const generic = qualityGradingErrorAnnouncement({ code: 'error', message: 'timeout' });
    expect(generic).toBe('AI quality grading is failing: timeout.');

    const update = versionUpdateAnnouncement('v1.4.0');
    expect(update).toBe('MusicHoarder v1.4.0 is available.');
    expect(update).not.toContain('Dismiss');
    expect(update).not.toContain('View release notes');
  });

  it('formats chat, pipeline, and wishlist announcements concisely', () => {
    const peerMsg: ChatMessage = {
      id: 2,
      conversationId: 'c1',
      senderId: 'u2',
      mine: false,
      kind: 'text',
      text: 'Check out this album',
      createdAtUtc: '2026-01-01T00:00:00Z'
    };
    expect(incomingChatAnnouncement('Sam', [])).toBeNull();
    expect(incomingChatAnnouncement('Sam', [peerMsg])).toBe(
      'New message from Sam: Check out this album'
    );
    expect(incomingChatAnnouncement('Sam', [peerMsg, { ...peerMsg, id: 3 }])).toBe(
      '2 new messages from Sam'
    );

    expect(quoteJumpAnnouncement('Alex', peerMsg)).toBe(
      'Jumped to message from Alex: Check out this album'
    );
    expect(quoteJumpAnnouncement('Alex', { ...peerMsg, mine: true })).toBe(
      'Jumped to your message: Check out this album'
    );
    expect(
      quoteJumpAnnouncement('   ', { ...peerMsg, text: '', link: { url: 'https://example.com' } })
    ).toBe('Jumped to message from sender: shared a link');
    expect(
      quoteJumpAnnouncement('Alex', {
        ...peerMsg,
        text: 'a'.repeat(200)
      })
    ).toBe(`Jumped to message from Alex: ${'a'.repeat(157)}…`);

    expect(pipelineStateAnnouncement(null, 'idle')).toBeNull();
    expect(pipelineStateAnnouncement('idle', 'running')).toBe('Import pipeline running.');
    expect(pipelineStateAnnouncement('running', 'paused')).toBe('Import pipeline paused.');
    expect(pipelineStateAnnouncement('running', 'idle')).toBe('Import pipeline completed.');
    expect(pipelineStateAnnouncement('paused', 'idle')).toBe('Import pipeline idle.');

    const failedActivity: ApiOverviewActivity = {
      id: 'a1',
      kind: 'failed',
      at: '2026-01-01T00:00:00Z',
      time: '12:00:00',
      subject: { type: 'song', songId: 1, title: 'Track One', artist: 'Artist A' }
    };
    expect(pipelineActivityFailureAnnouncement([failedActivity])).toContain('Import failed:');
    expect(pipelineActivityMilestoneAnnouncement([{ ...failedActivity, kind: 'added' }])).toContain(
      'Track One'
    );

    expect(wishlistFilterAnnouncement('Failed', false, 0)).toBe('No wishlist items (failed).');
    expect(wishlistFilterAnnouncement('All', true, 0)).toBe('No wishlist items yet.');
    expect(wishlistFilterAnnouncement('Pending', false, 3)).toBe('Pending filter: 3 items.');

    expect(wishlistLoadMoreAnnouncement(0, 200, 200)).toBe(
      'No more tracks loaded. Showing 200 of 200.'
    );
    expect(wishlistLoadMoreAnnouncement(1, 201, 201)).toBe(
      'Loaded 1 more track. Showing 201 of 201.'
    );
    expect(wishlistLoadMoreAnnouncement(50, 250, 450)).toBe(
      'Loaded 50 more tracks. Showing 250 of 450.'
    );
    expect(wishlistLoadMoreAnnouncement(200, 1200, 1500)).toBe(
      'Loaded 200 more tracks. Showing 1,200 of 1,500.'
    );
  });
});

describe('LoadErrorState adoption and live status wiring across views', () => {
  const srcRoot = resolve(import.meta.dirname, '..', '..');
  const readSrc = (relPath: string) => readFileSync(resolve(srcRoot, relPath), 'utf8');

  it('uses LoadErrorState with distinct channels for Spotify liked, playlists, and playlist track errors', () => {
    const spotifyPage = readSrc('routes/(app)/spotify/+page.svelte');
    expect(spotifyPage).toContain('announceChannel="spotify-liked-error"');
    expect(spotifyPage).toContain('onRetry={() => loadLikedSongs(likedOffset)}');
    expect(spotifyPage).toContain('announceChannel="spotify-playlists-error"');
    expect(spotifyPage).toContain('onRetry={loadPlaylists}');

    const playlistDetail = readSrc('lib/components/spotify/PlaylistDetailView.svelte');
    expect(playlistDetail).toContain('<LoadErrorState');
    expect(playlistDetail).toContain('variant="empty"');
    expect(playlistDetail).toContain('announceChannel="spotify-playlist-tracks-error"');
    expect(playlistDetail).toContain('onRetry={() => loadTracks(offset)}');
  });

  it('announces loading states politely and uses LoadErrorState in playlist and library views', () => {
    const playlists = readSrc('lib/components/v2/PlaylistsV2.svelte');
    expect(playlists).toContain('role="status"');
    expect(playlists).toContain('<Loader2 class="size-4 animate-spin" aria-hidden="true" />');
    expect(playlists).toContain("liveAnnouncer.announce('Loading playlists…'");
    expect(playlists).toContain('<LoadErrorState');
    expect(playlists).toContain('onRetry={() => playlistsStore.load()}');

    const playlistDetail = readSrc('lib/components/v2/PlaylistDetailV2.svelte');
    expect(playlistDetail.match(/role="status"/g)?.length).toBeGreaterThanOrEqual(2);
    expect(
      playlistDetail.match(/<Loader2 class="size-4 animate-spin" aria-hidden="true" \/>/g)?.length
    ).toBeGreaterThanOrEqual(2);
    expect(playlistDetail).toContain("liveAnnouncer.announce('Loading playlist…'");
    expect(playlistDetail).toContain("liveAnnouncer.announce('Loading tracks…'");
    expect(playlistDetail).toContain('<LoadErrorState');
    expect(playlistDetail).toContain('onRetry={() => playlistsStore.load()}');

    const overview = readSrc('lib/components/v2/LibraryOverviewV2.svelte');
    expect(overview).toContain('role="status"');
    expect(overview).toContain("liveAnnouncer.announce('Loading your library…'");
    expect(overview).toContain('announceChannel="library-overview-error"');
  });

  it('adopts LoadErrorState and live zero-result search status in following and discography views', () => {
    const following = readSrc('lib/components/v2/FollowingV2.svelte');
    expect(following).toContain('role="status"');
    expect(following).toContain("channel: 'following-artist-search'");
    expect(following).toContain('<LoadErrorState');
    expect(following).toContain('announceChannel="following-load-error"');
    expect(following).toContain('onRetry={() => load()}');
    expect(following).toContain('retryLabel="Try again"');
    expect(following).toContain('announce={false}');
    expect(following).toContain('role="alert"');
    expect(following).toContain('aria-live="off"');

    const followingSearch = readSrc('lib/components/v2/following-artist-search.ts');
    expect(followingSearch).toContain("deps.onAnnounce(classified.message, 'assertive')");
    expect(followingSearch).toContain("err.code === 'provider_disabled'");
    expect(followingSearch).toContain('new AbortController()');

    const discography = readSrc('lib/components/v2/ArtistDiscographyV2.svelte');
    expect(discography.match(/<LoadErrorState/g)?.length).toBe(2);
    expect(discography).toContain('announceChannel="artist-discography-error"');
    expect(discography).toContain('announceChannel="artist-discography-unavailable"');
    expect(discography).toContain('page.load(page.artist)');
  });

  it('announces spotifyError assertively and banner updates with matching politeness in PlaylistSyncV2', () => {
    const sync = readSrc('lib/components/v2/PlaylistSyncV2.svelte');
    expect(sync).toContain("channel: 'playlist-sync-spotify-error'");
    expect(sync).toContain("channel: 'playlist-sync-banner'");
    expect(sync).toContain("politeness: next.type === 'error' ? 'assertive' : 'polite'");
    expect(sync).toContain('role="alert"');
    expect(sync).toContain('aria-live="off"');
  });

  it('mounts LiveAnnouncer once in root +layout.svelte and removes it from AppShellV2', () => {
    const rootLayout = readSrc('routes/+layout.svelte');
    const appShell = readSrc('lib/components/v2/AppShellV2.svelte');

    expect(rootLayout).toContain(
      "import LiveAnnouncer from '#lib/components/LiveAnnouncer.svelte'"
    );
    expect(rootLayout.match(/<LiveAnnouncer\s*\/>/g)).toHaveLength(1);
    expect(appShell).not.toContain('<LiveAnnouncer');
    expect(appShell).not.toContain('LiveAnnouncer.svelte');
  });

  it('formats video volume, directional skip, clip-ended, audit, quality, and history announcements concisely', () => {
    expect(videoVolumeAnnouncement(0)).toBe('Volume 0%');
    expect(videoVolumeAnnouncement(0.65)).toBe('Volume 65%');
    expect(videoVolumeAnnouncement(1.2)).toBe('Volume 100%');

    expect(videoSkipAnnouncement(0)).toBeNull();
    expect(videoSkipAnnouncement(1)).toBe('Forward 1 second');
    expect(videoSkipAnnouncement(10)).toBe('Forward 10 seconds');
    expect(videoSkipAnnouncement(-1)).toBe('Back 1 second');
    expect(videoSkipAnnouncement(-15)).toBe('Back 15 seconds');

    expect(videoClipEndedAnnouncement()).toBe('Clip ended — song continues.');

    expect(
      musicVideoAuditAnnouncement({
        measured: 0,
        staticCount: 0,
        staticBytes: 0,
        totalBytes: 0
      })
    ).toBe('No stored videos could be measured.');
    expect(
      musicVideoAuditAnnouncement({
        measured: 12,
        staticCount: 0,
        staticBytes: 0,
        totalBytes: 100 * 1024 * 1024
      })
    ).toBe('Scanned 12 videos: no still-image videos found.');
    expect(
      musicVideoAuditAnnouncement(
        {
          measured: 1,
          staticCount: 1,
          staticBytes: 5 * 1024 * 1024,
          totalBytes: 5 * 1024 * 1024
        },
        5 * 1024 * 1024
      )
    ).toBe('Scanned 1 video: 1 still image found, 5 MB reclaimed.');

    expect(qualityListAnnouncement(0, 0)).toBe('No tracks in this bucket.');
    expect(qualityListAnnouncement(1, 1)).toBe('1 track.');
    expect(qualityListAnnouncement(12, 12)).toBe('12 tracks.');
    expect(qualityListAnnouncement(300, 450)).toBe('Showing 300 of 450 tracks.');

    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: true,
        anythingInWindow: false
      })
    ).toBe('Nothing went wrong in this range.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: true,
        hasSelectedCategories: false,
        anythingInWindow: true,
        range: '7'
      })
    ).toBe('Nothing went wrong in this range.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: true,
        hasSelectedCategories: true,
        anythingInWindow: true,
        range: '7'
      })
    ).toBe('No problems in the categories you picked.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: true,
        hasSelectedCategories: true,
        anythingInWindow: false,
        range: '30'
      })
    ).toBe('Nothing went wrong in this range.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 5,
        problemCount: 0,
        problemsOnly: false,
        anythingInWindow: true
      })
    ).toBe('Nothing in the categories you picked.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 5,
        problemCount: 0,
        problemsOnly: false,
        hasSelectedCategories: true,
        anythingInWindow: true,
        range: '7'
      })
    ).toBe('Nothing in the categories you picked.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: false,
        hasSelectedCategories: false,
        anythingInWindow: true,
        range: '7'
      })
    ).toBe('Nothing happened in this range.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: false,
        anythingInWindow: false
      })
    ).toBe('Nothing happened in this range.');
    expect(
      historySummaryAnnouncement({
        count: 0,
        totalEvents: 0,
        problemCount: 0,
        problemsOnly: false,
        hasSelectedCategories: true,
        anythingInWindow: false,
        range: 'custom'
      })
    ).toBe('Nothing happened in this range.');
    expect(
      historySummaryAnnouncement({
        count: 4,
        totalEvents: 10,
        problemCount: 2,
        problemsOnly: false,
        anythingInWindow: true
      })
    ).toBe('10 events, 2 need a look.');
    expect(
      historySummaryAnnouncement({
        count: 1,
        totalEvents: 1,
        problemCount: 1,
        problemsOnly: true,
        anythingInWindow: true
      })
    ).toBe('1 event.');
  });

  it('removes role="status" from VideoOsd overlays and routes volume, skip, and state through throttled liveAnnouncer channels', () => {
    const osdSrc = readSrc('lib/components/file-browser/VideoOsd.svelte');
    expect(osdSrc).not.toContain('role="status"');
    expect(osdSrc).toContain("channel: 'video-osd-volume'");
    expect(osdSrc).toContain("channel: 'video-osd-skip'");
    expect(osdSrc).toContain("channel: 'video-osd-state'");
    expect(osdSrc).toContain('videoVolumeAnnouncement(volume.level)');
    expect(osdSrc).toContain('videoSkipAnnouncement(skip.total)');

    const { body } = render(VideoOsd, {
      props: {
        volume: { level: 0.8, key: 1 },
        skip: { total: -10, key: 2 },
        holding: true,
        loading: true,
        resumedAt: null,
        onStartOver: () => {}
      }
    });
    expect(body).not.toContain('role="status"');
    expect(body).toContain('80%');
    expect(body).toContain('10 seconds');
  });

  it('wires VideoWatchTab, LyricsPanel, share page, and StorageBreakdownDialog through liveAnnouncer', () => {
    const watchTab = readSrc('lib/components/file-browser/VideoWatchTab.svelte');
    expect(watchTab).toContain('videoClipEndedAnnouncement()');
    expect(watchTab).toContain("channel: 'video-clip-ended'");

    const lyricsPanel = readSrc('lib/components/file-browser/LyricsPanel.svelte');
    expect(lyricsPanel).toContain("channel: 'lyrics-load'");
    expect(lyricsPanel).toContain("channel: 'lyrics-error'");
    expect(lyricsPanel).toContain("politeness: 'assertive'");
    expect(lyricsPanel).toContain("channel: 'lyrics-recheck'");
    expect(lyricsPanel).toContain("channel: 'lyrics-recheck-error'");

    const sharePage = readSrc('routes/share/[token]/+page.svelte');
    expect(sharePage).toContain("channel: 'share-lyrics-load'");
    expect(sharePage).toContain("channel: 'share-lyrics-error'");
    expect(sharePage).toContain("politeness: 'assertive'");

    const storageDialog = readSrc('lib/components/v2/StorageBreakdownDialog.svelte');
    expect(storageDialog).toContain("channel: 'storage-breakdown-status'");
    expect(storageDialog).toContain("channel: 'storage-breakdown-error'");
    expect(storageDialog).toContain("politeness: 'assertive'");
  });

  it('wires quality, background work, grader trial, directory tree, QualityList, and HistoryV2 announcements', () => {
    const qualityPage = readSrc('routes/(app)/quality/+page.svelte');
    expect(qualityPage).toContain('<GradingNotices');

    const gradingNotices = readSrc('lib/components/quality/GradingNotices.svelte');
    expect(gradingNotices).toContain('qualityGradingErrorAnnouncement(gradingError)');
    expect(gradingNotices).toContain("channel: 'quality-grading-error'");
    expect(gradingNotices).toContain('role="alert"');
    expect(gradingNotices).toContain('aria-live="off"');

    const bgWork = readSrc('lib/components/background-work/BackgroundWorkSection.svelte');
    expect(bgWork).toContain("channel: 'background-work-error'");
    expect(bgWork).toContain("politeness: 'assertive'");
    expect(bgWork).toContain('role="alert"');
    expect(bgWork).toContain('aria-live="off"');

    const graderTrial = readSrc('routes/(app)/grader-trial/+page.svelte');
    expect(graderTrial).toContain('<LoadErrorState');
    expect(graderTrial).toContain('announceChannel="grader-trial-error"');
    expect(graderTrial).toContain('onRetry={load}');

    const dirRow = readSrc('lib/components/directories/DirectoryTreeRow.svelte');
    expect(dirRow).toContain('`directory-files-${node.path}`');
    expect(dirRow).toContain('`directory-files-error-${node.path}`');
    expect(dirRow).toContain("politeness: 'polite'");
    expect(dirRow).toContain("politeness: 'assertive'");

    const qualityList = readSrc('lib/components/quality/QualityList.svelte');
    expect(qualityList).toContain('qualityListAnnouncement(songs.length, total)');
    expect(qualityList).toContain("channel: 'quality-list-status'");

    const historyV2 = readSrc('lib/components/v2/HistoryV2.svelte');
    expect(historyV2).toContain('resolveHistoryEmptyState(');
    expect(historyV2).toContain('historySummaryAnnouncement(');
    expect(historyV2).toContain("channel: 'history-status'");
    expect(historyV2).toContain('announceChannel="history-load-error"');
    expect(historyV2).toContain('announceChannel="history-load-more-error"');
    expect(historyV2).not.toContain('role="alert"');
  });

  it('wires inline action feedback in NowPlayingInfo, MusicVideoAuditCard, YouTubeCookiesCard, SettingsV2, and PeopleCard', () => {
    const nowPlaying = readSrc('lib/components/file-browser/now-playing/NowPlayingInfo.svelte');
    expect(nowPlaying).toContain("channel: 'now-playing-copy'");
    expect(nowPlaying).toContain("channel: 'now-playing-grade'");
    expect(nowPlaying).toContain("channel: 'now-playing-enrich'");
    expect(nowPlaying).toContain("channel: 'now-playing-upgrade'");
    expect(nowPlaying).toContain("channel: 'now-playing-reset'");

    const auditCard = readSrc('lib/components/settings/MusicVideoAuditCard.svelte');
    expect(auditCard).toContain('musicVideoAuditAnnouncement(audit)');
    expect(auditCard).toContain("channel: 'music-video-audit'");
    expect(auditCard).toContain("channel: 'music-video-audit-error'");
    expect(auditCard).toContain('<StatusLine tone="error" role={null}>');

    const ytCookies = readSrc('lib/components/settings/YouTubeCookiesCard.svelte');
    expect(ytCookies).toContain("channel: 'youtube-cookies'");
    expect(ytCookies).toContain("channel: 'youtube-cookies-error'");
    expect(ytCookies).toContain('<StatusLine tone="error" role={null}>');
    expect(ytCookies).toContain('<StatusLine tone="success" role={null}>');

    const settingsV2 = readSrc('lib/components/v2/SettingsV2.svelte');
    expect(settingsV2).toContain("channel: 'settings-copy'");
    expect(settingsV2).not.toContain('<p class="sr-only" role="status">{liveMessage}</p>');

    const sourcesSection = readSrc('lib/components/settings/SourcesSection.svelte');
    expect(sourcesSection).toContain("channel: 'settings-copy'");
    expect(sourcesSection).toContain("channel: 'settings-status'");

    const providersSection = readSrc('lib/components/settings/ProvidersSection.svelte');
    expect(providersSection).toContain("channel: 'settings-status'");

    const outputSection = readSrc('lib/components/settings/OutputSection.svelte');
    expect(outputSection).toContain("channel: 'settings-status'");

    const peopleCard = readSrc('lib/components/settings/PeopleCard.svelte');
    expect(peopleCard).toContain("channel: 'people-copy'");
    expect(peopleCard).toContain("channel: 'people-loading'");
  });

  it('makes chat message items programmatically focusable with focus-visible styling and wires quote jump announcements', () => {
    const chatThread = readSrc('lib/components/chat/ChatThread.svelte');
    expect(chatThread).toMatch(
      /<li[\s\S]*?id=\{messageElementId\(message\.id\)\}[\s\S]*?tabindex="-1"/
    );
    expect(chatThread).toContain('focus-visible:ring-ring');
    expect(chatThread).toContain('focus-visible:ring-2');
    expect(chatThread).toContain('focus-visible:outline-hidden');
    expect(chatThread).toContain('createShowMessage(');
    expect(chatThread).toContain('liveAnnouncer.announce(message, options)');
  });

  it('renders SheetStatusNotice with role="status", aria-live="off", and decorative aria-hidden spinners', () => {
    const loading = render(SheetStatusNotice, {
      props: {
        kind: 'loading',
        message: 'Loading timeline…',
        announceChannel: 'album-timeline-loading'
      }
    });
    expect(loading.body).toContain('role="status"');
    expect(loading.body).toContain('aria-live="off"');
    expect(loading.body).toContain('aria-hidden="true"');
    expect(loading.body).toContain('Loading timeline…');

    const srOnlyLoading = render(SheetStatusNotice, {
      props: {
        kind: 'loading',
        message: 'Loading friends…',
        srOnlyMessage: true,
        announceChannel: 'share-friends-loading'
      }
    });
    expect(srOnlyLoading.body).toContain('role="status"');
    expect(srOnlyLoading.body).toContain('aria-live="off"');
    expect(srOnlyLoading.body).toContain('<span class="sr-only">Loading friends…</span>');

    const empty = render(SheetStatusNotice, {
      props: {
        kind: 'empty',
        message: 'No events recorded for this album yet.',
        announce: false
      }
    });
    expect(empty.body).toContain('role="status"');
    expect(empty.body).not.toContain('aria-live="off"');
    expect(empty.body).toContain('No events recorded for this album yet.');

    const noticeSrc = readSrc('lib/components/ui/sheet-status-notice/sheet-status-notice.svelte');
    expect(noticeSrc).toContain('liveAnnouncer.announce(message');
  });

  it('wires ManageVideoSheet, AlbumTimelineDialog, ProvenanceSheet, QualityDetail, and ShareWithFriendDialog to liveAnnouncer and shared status primitives', () => {
    const manageVideo = readSrc('lib/components/file-browser/now-playing/ManageVideoSheet.svelte');
    expect(manageVideo).toContain(
      "footerRole={info?.status === 'Failed' && info.lastError ? 'alert' : undefined}"
    );
    expect(manageVideo).toContain("channel: 'manage-video-search'");
    expect(manageVideo).toContain("channel: 'manage-video-search-error'");
    expect(manageVideo).toContain("politeness: 'polite'");
    expect(manageVideo).toContain("politeness: 'assertive'");
    expect(manageVideo).toContain('role="status"');
    expect(manageVideo).toContain('aria-live="off"');
    for (const spinner of manageVideo.match(/<Loader2[\s\S]*?\/>/g) ?? []) {
      expect(spinner).toContain('aria-hidden="true"');
    }

    const timeline = readSrc('lib/components/file-browser/AlbumTimelineDialog.svelte');
    expect(timeline).toContain('<SheetStatusNotice');
    expect(timeline).toContain('announceChannel="album-timeline-loading"');
    expect(timeline).toContain('announceChannel="album-timeline-empty"');
    expect(timeline).toContain('<LoadErrorState');
    expect(timeline).toContain('announceChannel="album-timeline-error"');
    expect(timeline).toContain('onRetry={retry}');

    const provenance = readSrc('lib/components/file-browser/ProvenanceSheet.svelte');
    expect(provenance).toContain('<SheetStatusNotice');
    expect(provenance).toContain('announceChannel="provenance-loading"');
    expect(provenance).toContain('announceChannel="provenance-empty"');
    expect(provenance).toContain('<LoadErrorState');
    expect(provenance).toContain('announceChannel="provenance-error"');
    expect(provenance).toContain('onRetry={() => onRetry?.()}');

    const albumPage = readSrc('lib/components/file-browser/AlbumPage.svelte');
    expect(albumPage).toContain('onRetry={retryProvenance}');

    const qualityDetail = readSrc('lib/components/quality/QualityDetail.svelte');
    expect(qualityDetail).toContain("channel: 'quality-detail-dossier-loading'");
    expect(qualityDetail).toContain("channel: 'quality-detail-track-loading'");
    expect(qualityDetail).toContain('<LoadErrorState');
    expect(qualityDetail).toContain('announceChannel="quality-dossier-error"');
    expect(qualityDetail).toContain("politeness: 'polite'");
    expect(
      qualityDetail.match(/role="status"[\s\S]*?aria-live="off"/g)?.length
    ).toBeGreaterThanOrEqual(2);
    for (const spinner of qualityDetail.match(/<Loader2[\s\S]*?\/>/g) ?? []) {
      expect(spinner).toContain('aria-hidden="true"');
    }

    const shareDialog = readSrc('lib/components/file-browser/ShareWithFriendDialog.svelte');
    expect(shareDialog).toContain('announceChannel="share-friends-error"');
    expect(shareDialog).toContain('announceChannel="share-friends-loading"');
    expect(shareDialog).toContain("channel: 'share-friends-empty'");
    expect(shareDialog).toContain("channel: 'share-friends-save'");
    expect(shareDialog).toContain("channel: 'share-friends-save-error'");
    expect(shareDialog).toContain("politeness: 'assertive'");
    expect(shareDialog).toContain('<SwitchRow');
    expect(shareDialog).toContain('busy={busyId === friend.id}');

    const switchRow = readSrc('lib/components/settings/SwitchRow.svelte');
    expect(switchRow).toContain("aria-busy={busy ? 'true' : undefined}");
    expect(switchRow).toContain("aria-disabled={busy ? 'true' : undefined}");
    for (const spinner of switchRow.match(/<Loader2[\s\S]*?\/>/g) ?? []) {
      expect(spinner).toContain('aria-hidden="true"');
    }
  });

  it('wires WishlistV2 pagination live announcements, removes nested role="alert" from loadMoreRow, and adds tabindex="-1" focus targets', () => {
    const wishlist = readSrc('lib/components/v2/WishlistV2.svelte');
    expect(wishlist).toContain('wishlistLoadMoreAnnouncement(');
    expect(wishlist).toContain("'wishlist-load-more-user'");
    expect(wishlist).toContain("'wishlist-load-more-albumfill'");
    expect(wishlist).toContain("'wishlist-load-more-error-user'");
    expect(wishlist).toContain("'wishlist-load-more-error-albumfill'");
    expect(wishlist).toContain('source != null || errorIsPermission');
    expect(wishlist).not.toContain('role="alert"');
    expect(wishlist).toMatch(
      /<li[\s\S]*?data-wishlist-item-id=\{item\.id\}[\s\S]*?tabindex="-1"[\s\S]*?focus-visible:ring-ring/
    );
    expect(wishlist).toContain('bind:ref={albumFillToggleRef}');
    expect(wishlist).toMatch(/<h2[\s\S]*?bind:this=\{requestedHeadingRef\}[\s\S]*?tabindex="-1"/);
  });

  it('adopts SkeletonRegion with view-specific labels and no duplicate aria-busy wrappers across all ten views', () => {
    const skeletonRegionSrc = readSrc('lib/components/ui/skeleton/skeleton-region.svelte');
    expect(skeletonRegionSrc).toContain('role="status"');
    expect(skeletonRegionSrc).toContain('aria-busy="true"');
    expect(skeletonRegionSrc).toContain("aria-live={announce ? 'off' : undefined}");
    expect(skeletonRegionSrc).toContain('<span class="sr-only">{label}</span>');
    expect(skeletonRegionSrc).toContain('aria-hidden="true"');

    const skeletonSrc = readSrc('lib/components/ui/skeleton/skeleton.svelte');
    expect(skeletonSrc).toContain('aria-hidden="true"');

    const migratedViews = [
      {
        path: 'lib/components/chat/PeoplePicker.svelte',
        label: 'Loading people…',
        channel: 'people-picker-loading'
      },
      {
        path: 'lib/components/chat/ChatsV2.svelte',
        label: 'Loading conversations…',
        channel: 'chats-loading'
      },
      {
        path: 'lib/components/v2/ShareLinksV2.svelte',
        label: 'Loading share links…',
        channel: 'share-links-loading'
      },
      {
        path: 'lib/components/shares/ShareLinkDetail.svelte',
        label: 'Loading share link…',
        channel: 'share-link-detail-loading'
      },
      {
        path: 'lib/components/v2/SongReportsV2.svelte',
        label: 'Loading reported downloads…',
        channel: 'song-reports-loading'
      },
      {
        path: 'routes/(app)/album-quality/+page.svelte',
        label: 'Loading album grades…',
        channel: 'album-quality-loading'
      },
      {
        path: 'routes/(app)/performance/+page.svelte',
        label: 'Loading performance snapshots…',
        channel: 'performance-loading'
      },
      {
        path: 'routes/(app)/stats/+page.svelte',
        label: 'Loading library stats…',
        channel: 'stats-loading'
      },
      {
        path: 'routes/(app)/clean-edits/+page.svelte',
        label: 'Loading clean edit check…',
        channel: 'clean-edits-loading'
      },
      {
        path: 'lib/components/v2/PipelineErrorsV2.svelte',
        label: 'Loading pipeline errors…',
        channel: 'pipeline-errors-loading'
      }
    ];

    for (const view of migratedViews) {
      const src = readSrc(view.path);
      expect(src, view.path).toContain('<SkeletonRegion');
      expect(src, view.path).toContain(`label="${view.label}"`);
      expect(src, view.path).toContain(`announceChannel="${view.channel}"`);
      expect(src, view.path).not.toContain('aria-busy="true"');
    }
  });

  it('formats album provider match, album grade, and people picker announcements concisely', () => {
    expect(albumProviderMatchAnnouncement('linked')).toBe('Album linked to providers.');
    expect(albumProviderMatchAnnouncement('localOnly')).toBe(
      'No provider match found. Album is local only.'
    );
    expect(albumProviderMatchAnnouncement('error')).toBe('Could not check provider matches.');
    expect(albumProviderMatchAnnouncement('pending')).toBe('Still checking provider matches.');

    expect(albumGradeAnnouncement({ graded: true, verdict: 'Good', score: 92 })).toBe(
      'Graded Good, score 92.'
    );
    expect(albumGradeAnnouncement({ graded: true, verdict: 'Excellent', score: null })).toBe(
      'Graded Excellent.'
    );
    expect(albumGradeAnnouncement({ graded: false })).toBe('Grading complete.');

    expect(peoplePickerStatusAnnouncement('sam', 0, 8)).toBe('No people match "sam".');
    expect(peoplePickerStatusAnnouncement('sam', 1, 8)).toBe('1 person matching "sam".');
    expect(peoplePickerStatusAnnouncement('al', 3, 8)).toBe('3 people matching "al".');
    expect(peoplePickerStatusAnnouncement('', 8, 8)).toBe('Showing all 8 people.');
    expect(peoplePickerStatusAnnouncement('', 1, 1)).toBe('Showing all 1 person.');
    expect(peoplePickerStatusAnnouncement('', 0, 0)).toBe('');
  });

  it('supports optional role prop on EmptyState and mounts a persistent status region in PeoplePicker', () => {
    const defaultEmpty = render(EmptyState, { props: { title: 'Nothing here' } });
    expect(defaultEmpty.body).toContain('role="status"');

    const mutedEmpty = render(EmptyState, { props: { title: 'No one by that name', role: null } });
    expect(mutedEmpty.body).not.toContain('role="status"');

    const picker = render(PeoplePicker, {
      props: {
        people: [
          { id: 'u1', name: 'Alice', email: 'alice@example.com', isAdmin: false },
          { id: 'u2', name: 'Bob', email: 'bob@example.com', isAdmin: false }
        ],
        onpick: () => {}
      }
    });
    expect(picker.body).toMatch(
      /<span class="sr-only" role="status" aria-live="polite" aria-atomic="true"><\/span>/
    );
  });

  it('wires InstanceSettingsCard, AlbumPage, and PeoplePicker live announcements without duplicate regions', () => {
    const instanceSettings = readSrc('lib/components/settings/InstanceSettingsCard.svelte');
    expect(instanceSettings).toContain("channel: 'instance-settings-unsaved'");
    expect(instanceSettings).toContain('throttleMs: 1000');
    expect(instanceSettings).toContain("channel: 'instance-settings-save'");
    expect(instanceSettings).toContain("channel: 'instance-settings-error'");
    expect(instanceSettings).toContain('announceChannel="instance-settings-load-error"');
    expect(instanceSettings).toContain("channel: 'instance-settings-load-error'");
    expect(instanceSettings).toContain("politeness: 'polite'");
    expect(instanceSettings).toContain("politeness: 'assertive'");
    expect(instanceSettings).toContain("liveAnnouncer.announce('Discarded unsaved changes.'");
    expect(instanceSettings).not.toContain('aria-live="polite"');
    expect(instanceSettings).not.toMatch(/<StatusLine(?![^>]*role=\{null\})/);
    expect(instanceSettings.match(/<StatusLine[^>]*role=\{null\}/g)?.length).toBe(3);

    const albumPage = readSrc('lib/components/file-browser/AlbumPage.svelte');
    expect(albumPage).toContain("channel: 'album-provider-match'");
    expect(albumPage).toContain('albumProviderMatchAnnouncement(d.status)');
    expect(albumPage).toContain("albumProviderMatchAnnouncement('error')");
    expect(albumPage).toContain("channel: 'album-grade'");
    expect(albumPage).toContain('albumGradeAnnouncement(albumGrade)');
    expect(albumPage).toContain("liveAnnouncer.announce('Could not grade this album.'");
    expect(albumPage).toContain("politeness: 'polite'");
    expect(albumPage).toContain("politeness: 'assertive'");

    const peoplePicker = readSrc('lib/components/chat/PeoplePicker.svelte');
    expect(peoplePicker).toContain('peoplePickerStatusAnnouncement(');
    expect(peoplePicker).toContain(
      '<span class="sr-only" role="status" aria-live="polite" aria-atomic="true">{liveStatus}</span>'
    );
    expect(peoplePicker).toMatch(
      /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?title="No one by that name"/
    );
  });

  it('wires useSearchStatusAnnouncer across all nine search views and mutes search-miss EmptyState roles', () => {
    const views: { path: string; channels: string[]; emptyStatePattern?: RegExp }[] = [
      {
        path: 'lib/components/v2/LibraryTracksViewV2.svelte',
        channels: ['library-tracks-search'],
        emptyStatePattern: /<LibrarySearchEmptyStateV2\b/
      },
      {
        path: 'lib/components/v2/LibraryAlbumsViewV2.svelte',
        channels: ['library-albums-search'],
        emptyStatePattern: /<LibrarySearchEmptyStateV2\b/
      },
      {
        path: 'lib/components/v2/LibraryArtistsViewV2.svelte',
        channels: ['library-artists-search'],
        emptyStatePattern: /<LibrarySearchEmptyStateV2\b/
      },
      {
        path: 'lib/components/v2/YourLibraryV2.svelte',
        channels: ['your-library-search'],
        emptyStatePattern: /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No results for/
      },
      {
        path: 'lib/components/v2/PlaylistsV2.svelte',
        channels: ['playlists-search'],
        emptyStatePattern: /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No results for/
      },
      {
        path: 'lib/components/v2/DiscoverV2.svelte',
        channels: ['discover-search']
      },
      {
        path: 'routes/(app)/directories/+page.svelte',
        channels: ['directories-search'],
        emptyStatePattern:
          /<EmptyState[\s\S]*?role=\{query\.trim\(\) \? null : undefined\}[\s\S]*?No matching folders/
      },
      {
        path: 'routes/(app)/spotify/+page.svelte',
        channels: ['spotify-liked-search', 'spotify-playlists-search'],
        emptyStatePattern: /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No matching playlists/
      },
      {
        path: 'lib/components/spotify/PlaylistDetailView.svelte',
        channels: ['spotify-playlist-tracks-search'],
        emptyStatePattern: /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No matching tracks/
      }
    ];

    for (const view of views) {
      const src = readSrc(view.path);
      expect(src, `${view.path} should import useSearchStatusAnnouncer`).toContain(
        'useSearchStatusAnnouncer'
      );
      for (const channel of view.channels) {
        expect(src, `${view.path} should announce on channel ${channel}`).toContain(
          `channel: '${channel}'`
        );
      }
      if (view.emptyStatePattern) {
        expect(src, `${view.path} should mute search-miss EmptyState role`).toMatch(
          view.emptyStatePattern
        );
      }
    }

    const librarySearchEmptyState = readSrc('lib/components/v2/LibrarySearchEmptyStateV2.svelte');
    expect(librarySearchEmptyState).toMatch(
      /<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No results for/
    );

    const spotifyPage = readSrc('routes/(app)/spotify/+page.svelte');
    expect(spotifyPage).toMatch(/<EmptyState[\s\S]*?role=\{null\}[\s\S]*?No matches on this page/);
  });

  it('formats playback transfer and offline downloads announcements without button chrome', () => {
    const offline = offlineDownloadsAnnouncement();
    expect(offline).toBe('You’re offline. Play your downloaded music without a connection.');
    expect(offline).not.toContain('Open Downloads');

    expect(playbackTransferAnnouncement('Switching to Safari on iPhone…')).toBe(
      'Switching to Safari on iPhone…'
    );
    expect(playbackTransferAnnouncement('  Playing on MacBook  ')).toBe('Playing on MacBook');
    expect(playbackTransferAnnouncement('   ')).toBeNull();
    expect(playbackTransferAnnouncement(null)).toBeNull();
    expect(playbackTransferAnnouncement(undefined)).toBeNull();
  });

  it('removes aria-live from device buttons in MiniPlayer and TrackPanel while keeping aria-busy, and routes offline downloads banner in (app)/+layout.svelte through liveAnnouncer', () => {
    const miniPlayer = readSrc('lib/components/MiniPlayer.svelte');
    expect(miniPlayer).not.toContain('aria-live={transferring');
    expect(miniPlayer.match(/aria-busy=\{transferring \? 'true' : undefined\}/g)).toHaveLength(2);
    for (const button of miniPlayer.match(/<button[\s\S]*?<\/button>/g) ?? []) {
      expect(button).not.toContain('aria-live=');
    }

    const trackPanel = readSrc('lib/components/file-browser/TrackPanel.svelte');
    expect(trackPanel).toContain("aria-busy={transferring ? 'true' : undefined}");
    expect(trackPanel).not.toContain('aria-live="polite"');
    for (const button of trackPanel.match(/<button[\s\S]*?<\/button>/g) ?? []) {
      expect(button).not.toContain('aria-live=');
    }

    const appLayout = readSrc('routes/(app)/+layout.svelte');
    expect(appLayout).not.toContain('role="status"');
    expect(appLayout).toContain('offlineDownloadsAnnouncement()');
    expect(appLayout).toContain("channel: 'banner-offline-downloads'");
    expect(appLayout).toContain("politeness: 'polite'");
    expect(appLayout).toContain('let lastAnnounced: string | null = null;');
  });

  it('announces offline downloads status once on activation and resets the guard without clearing unrelated live messages', () => {
    liveAnnouncer.reset();
    let lastAnnounced: string | null = null;
    const syncOfflineBanner = (show: boolean) => {
      if (!show) {
        lastAnnounced = null;
        return;
      }
      const message = offlineDownloadsAnnouncement();
      if (message === lastAnnounced) return;
      lastAnnounced = message;
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'banner-offline-downloads'
      });
    };

    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    syncOfflineBanner(false);
    expect(liveAnnouncer.politeMessage).toBe('');
    expect(announceSpy).not.toHaveBeenCalled();

    syncOfflineBanner(true);
    syncOfflineBanner(true);
    expect(liveAnnouncer.politeMessage).toBe(
      'You’re offline. Play your downloaded music without a connection.'
    );
    expect(announceSpy).toHaveBeenCalledTimes(1);

    liveAnnouncer.announce('Other channel status', {
      politeness: 'polite',
      channel: 'other-channel'
    });
    syncOfflineBanner(false);
    expect(liveAnnouncer.politeMessage).toBe('Other channel status');

    syncOfflineBanner(true);
    expect(liveAnnouncer.politeMessage).toBe(
      'You’re offline. Play your downloaded music without a connection.'
    );
    expect(announceSpy).toHaveBeenCalledTimes(3);
  });

  it('wires PlaylistDetailV2 sort handlers, PlaylistImportSheet preview/reload status, PipelineErrorsV2 SkeletonRegion, and ScrobblingCard loading state', () => {
    expect(trackSortAnnouncement('Title', 'asc')).toBe('Sorted by Title, ascending');
    expect(playlistCustomOrderAnnouncement()).toBe('Sorted by Custom order');
    expect(playlistImportPreviewAnnouncement(12, 15)).toBe('12 of 15 tracks matched your library');
    expect(playlistImportPreviewAnnouncement(0, 15)).toBe('No tracks matched your library');

    const playlistDetail = readSrc('lib/components/v2/PlaylistDetailV2.svelte');
    expect(playlistDetail).toContain("channel: 'playlist-sort'");
    expect(playlistDetail).toContain('trackSortAnnouncement(PLAYLIST_SORT_LABELS[next], nextDir)');
    expect(playlistDetail).toContain('trackSortAnnouncement(PLAYLIST_SORT_LABELS[sortKey], next)');
    expect(playlistDetail).toContain('playlistCustomOrderAnnouncement()');
    const sortKeyFn = playlistDetail.match(/function setSortKey[\s\S]*?\n {2}\}/)?.[0] ?? '';
    const sortDirFn = playlistDetail.match(/function setSortDir[\s\S]*?\n {2}\}/)?.[0] ?? '';
    const resetFn = playlistDetail.match(/function resetToCustomOrder[\s\S]*?\n {2}\}/)?.[0] ?? '';
    expect(sortKeyFn).toContain('liveAnnouncer.announce(');
    expect(sortDirFn).toContain('liveAnnouncer.announce(');
    expect(resetFn).toContain('liveAnnouncer.announce(');

    const importSheet = readSrc('lib/components/v2/PlaylistImportSheet.svelte');
    expect(importSheet).toContain("liveAnnouncer.announce('Analyzing playlist…'");
    expect(importSheet).toContain('playlistImportPreviewAnnouncement(');
    expect(importSheet).toContain("channel: 'playlist-import-status'");
    expect(importSheet).toContain('aria-busy={parsing}');
    expect(importSheet).toContain('role="status" aria-live="off"');
    expect(importSheet.match(/footerRole=\{error \? 'alert' : undefined\}/g)).toHaveLength(2);
    expect(importSheet).not.toContain('aria-live="polite"');

    const pipelineErrorsRender = render(PipelineErrorsV2);
    expect(pipelineErrorsRender.body).toContain('data-slot="skeleton-region"');
    expect(pipelineErrorsRender.body).toContain('role="status"');
    expect(pipelineErrorsRender.body).toContain('aria-busy="true"');
    expect(pipelineErrorsRender.body).toContain('aria-live="off"');
    expect(pipelineErrorsRender.body).toContain('Loading pipeline errors…');

    const scrobblingSrc = readSrc('lib/components/settings/ScrobblingCard.svelte');
    expect(scrobblingSrc).toContain("liveAnnouncer.announce('Loading scrobbling settings…'");
    expect(scrobblingSrc).toContain("channel: 'scrobbling-loading'");
    expect(scrobblingSrc).toContain('role="status"');
    expect(scrobblingSrc).toContain('aria-busy="true"');
    expect(scrobblingSrc).toContain('aria-live="off"');
    expect(scrobblingSrc).not.toContain('aria-live="polite"');

    const scrobblingState = {
      account: {
        scrobblingStatus: null,
        scrobblingLoaded: false,
        scrobblingFailed: false
      }
    } as unknown as SettingsState;
    const scrobblingRender = render(ScrobblingCard, {
      props: {
        admin: false,
        settingsState: scrobblingState
      }
    });
    expect(scrobblingRender.body).toContain('Loading scrobbling settings…');
    expect(scrobblingRender.body).toContain('role="status"');
    expect(scrobblingRender.body).toContain('aria-busy="true"');
    expect(scrobblingRender.body).toContain('aria-live="off"');
  });
});

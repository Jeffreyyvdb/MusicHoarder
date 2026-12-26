import { render } from 'svelte/server';
import { beforeEach, describe, expect, it } from 'vitest';
import LiveAnnouncer from './LiveAnnouncer.svelte';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  albumGradeAnnouncement,
  albumProviderMatchAnnouncement,
  cleanEditRetryAnnouncement,
  cleanEditScanCompleteAnnouncement,
  cleanEditScanProgressAnnouncement,
  cleanEditScanStartAnnouncement,
  cleanEditScanStoppingAnnouncement,
  downloadSizeAnnouncement,
  historySummaryAnnouncement,
  incomingChatAnnouncement,
  musicVideoAuditAnnouncement,
  peoplePickerStatusAnnouncement,
  pipelineActivityFailureAnnouncement,
  pipelineActivityMilestoneAnnouncement,
  pipelineStateAnnouncement,
  qualityListAnnouncement,
  quoteJumpAnnouncement,
  sleepTimerAnnouncement,
  videoSkipAnnouncement,
  videoVolumeAnnouncement,
  wishlistFilterAnnouncement,
  wishlistLoadMoreAnnouncement
} from '#lib/announcements.ts';
import type { ApiOverviewActivity, ChatMessage } from '#lib/api-client.ts';

describe('LiveAnnouncer component', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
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

describe('Global banners and announcement copy helpers', () => {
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

describe('announcement copy for video, quality, history, albums and people', () => {
  it('formats video volume, directional skip, clip-ended, audit, quality, and history announcements concisely', () => {
    expect(videoVolumeAnnouncement(0)).toBe('Volume 0%');
    expect(videoVolumeAnnouncement(0.65)).toBe('Volume 65%');
    expect(videoVolumeAnnouncement(1.2)).toBe('Volume 100%');

    expect(videoSkipAnnouncement(0)).toBeNull();
    expect(videoSkipAnnouncement(1)).toBe('Forward 1 second');
    expect(videoSkipAnnouncement(10)).toBe('Forward 10 seconds');
    expect(videoSkipAnnouncement(-1)).toBe('Back 1 second');
    expect(videoSkipAnnouncement(-15)).toBe('Back 15 seconds');

    expect(
      musicVideoAuditAnnouncement({
        measured: 0,
        staticCount: 0
      })
    ).toBe('No stored videos could be measured.');
    expect(
      musicVideoAuditAnnouncement({
        measured: 12,
        staticCount: 0
      })
    ).toBe('Scanned 12 videos: no still-image videos found.');
    expect(musicVideoAuditAnnouncement({ measured: 1, staticCount: 1 })).toBe(
      'Scanned 1 video: 1 still image found.'
    );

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
        hasSelectedCategories: false,
        anythingInWindow: true,
        range: '7'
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

    expect(peoplePickerStatusAnnouncement('sam', 1, 8)).toBe('1 person matching "sam".');
    expect(peoplePickerStatusAnnouncement('al', 3, 8)).toBe('3 people matching "al".');

    expect(sleepTimerAnnouncement('duration', 900)).toBe('Sleep timer: pausing in 15:00.');
    expect(sleepTimerAnnouncement('duration', 3665)).toBe('Sleep timer: pausing in 1:01:05.');
    expect(sleepTimerAnnouncement('end_of_track', 0)).toBe('Sleep timer: pausing at end of track.');
    expect(sleepTimerAnnouncement('off', 0)).toBe('Sleep timer cancelled.');
  });

  it('formats clean-edit scan, retry, and download-size announcements concisely', () => {
    expect(cleanEditScanStartAnnouncement()).toBe('Clean edit check started.');
    expect(cleanEditScanStartAnnouncement(true)).toBe('Clean edit check already running.');
    expect(cleanEditScanStoppingAnnouncement()).toBe('Stopping clean edit check.');

    expect(cleanEditScanProgressAnnouncement({ processed: 0, total: 0 })).toBe(
      'Checking library for clean edits.'
    );
    expect(cleanEditScanProgressAnnouncement({ processed: 1, total: 1 })).toBe(
      'Checking 1 of 1 song.'
    );
    expect(cleanEditScanProgressAnnouncement({ processed: 24, total: 1200 })).toBe(
      'Checking 24 of 1,200 songs.'
    );

    expect(cleanEditScanCompleteAnnouncement(0)).toBe(
      'Clean edit check complete. No clean edits found.'
    );
    expect(cleanEditScanCompleteAnnouncement(1)).toBe(
      'Clean edit check complete. 1 clean edit found.'
    );
    expect(cleanEditScanCompleteAnnouncement(5)).toBe(
      'Clean edit check complete. 5 clean edits found.'
    );
    expect(cleanEditScanCompleteAnnouncement(2, 'Stopped by user')).toBe(
      'Clean edit check stopped. 2 clean edits found.'
    );

    expect(cleanEditRetryAnnouncement('Stronger', 'Waiting to look for the explicit version')).toBe(
      'Retried explicit search for Stronger: Waiting to look for the explicit version.'
    );
    expect(cleanEditRetryAnnouncement(null, null)).toBe('Retried explicit search for song.');

    const GB = 1024 ** 3;
    expect(downloadSizeAnnouncement(33 * GB, null)).toBe('About 33 GB.');
    expect(downloadSizeAnnouncement(33 * GB, 50 * GB)).toBe(
      'About 33 GB. This phone has 50 GB free.'
    );
    expect(downloadSizeAnnouncement(112 * GB, 50 * GB)).toBe(
      'About 112 GB. This phone has only 50 GB free, so not every song will fit.'
    );
  });
});

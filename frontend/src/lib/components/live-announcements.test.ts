import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import LiveAnnouncer from './LiveAnnouncer.svelte';
import { Root as AlertRoot } from './ui/alert/index.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  albumGradeAnnouncement,
  albumProviderMatchAnnouncement,
  historySummaryAnnouncement,
  incomingChatAnnouncement,
  musicVideoAuditAnnouncement,
  peoplePickerStatusAnnouncement,
  pipelineActivityFailureAnnouncement,
  pipelineActivityMilestoneAnnouncement,
  pipelineStateAnnouncement,
  qualityListAnnouncement,
  quoteJumpAnnouncement,
  videoClipEndedAnnouncement,
  videoSkipAnnouncement,
  videoVolumeAnnouncement,
  wishlistFilterAnnouncement,
  wishlistLoadMoreAnnouncement
} from '#lib/announcements.ts';
import type { ApiOverviewActivity, ChatMessage } from '#lib/api-client.ts';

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

describe('Alert component role alignment', () => {
  it('strips conflicting aria-live="polite" when role="alert" is active', () => {
    const { body } = render(AlertRoot, { props: { 'aria-live': 'polite' } });
    expect(body).toContain('role="alert"');
    expect(body).not.toContain('aria-live="polite"');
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

describe('LoadErrorState adoption and live status wiring across views', () => {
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
});

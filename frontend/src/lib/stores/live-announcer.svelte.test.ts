import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from './live-announcer.svelte';

describe('liveAnnouncer', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
    liveAnnouncer.reset();
  });

  afterEach(() => {
    liveAnnouncer.reset();
    vi.useRealTimers();
  });

  it('starts empty in both polite and assertive regions', () => {
    expect(liveAnnouncer.politeMessage).toBe('');
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });

  it('routes polite and assertive announcements to their respective regions', () => {
    expect(liveAnnouncer.announce('3 playlists matching "jazz".')).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('3 playlists matching "jazz".');
    expect(liveAnnouncer.assertiveMessage).toBe('');

    expect(
      liveAnnouncer.announce('Library source directory unreachable.', { politeness: 'assertive' })
    ).toBe(true);
    expect(liveAnnouncer.assertiveMessage).toBe('Library source directory unreachable.');
    expect(liveAnnouncer.politeMessage).toBe('3 playlists matching "jazz".');
  });

  it('ignores empty or whitespace-only messages', () => {
    expect(liveAnnouncer.announce('')).toBe(false);
    expect(liveAnnouncer.announce('   \n\t  ')).toBe(false);
    expect(liveAnnouncer.politeMessage).toBe('');
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });

  it('throttles repeated announcements on the same channel within throttleMs', () => {
    expect(
      liveAnnouncer.announce('New message from Alex: hey', {
        politeness: 'polite',
        channel: 'chat',
        throttleMs: 1500
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('New message from Alex: hey');

    vi.advanceTimersByTime(500);
    expect(
      liveAnnouncer.announce('New message from Alex: second', {
        politeness: 'polite',
        channel: 'chat',
        throttleMs: 1500
      })
    ).toBe(false);
    expect(liveAnnouncer.politeMessage).toBe('New message from Alex: hey');

    // A different channel is not throttled by the 'chat' channel.
    expect(
      liveAnnouncer.announce('Import pipeline running.', {
        politeness: 'polite',
        channel: 'pipeline-status',
        throttleMs: 1500
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('Import pipeline running.');

    // Once the throttle window elapses, the 'chat' channel accepts new messages again.
    vi.advanceTimersByTime(1000);
    expect(
      liveAnnouncer.announce('New message from Alex: third', {
        politeness: 'polite',
        channel: 'chat',
        throttleMs: 1500
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('New message from Alex: third');
  });

  it('allows immediate announcements on a channel when throttleMs is omitted', () => {
    expect(
      liveAnnouncer.announce('Milestone update', {
        politeness: 'polite',
        channel: 'pipeline-log',
        throttleMs: 5000
      })
    ).toBe(true);

    vi.advanceTimersByTime(100);
    expect(
      liveAnnouncer.announce('Import failed: Track 1', {
        politeness: 'polite',
        channel: 'pipeline-log'
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('Import failed: Track 1');
  });

  it('nudges identical consecutive messages by clearing and re-injecting on the next tick', () => {
    liveAnnouncer.announce('No playlists match "abc".', { politeness: 'polite' });
    expect(liveAnnouncer.politeMessage).toBe('No playlists match "abc".');

    // Repeating the same text clears immediately so screen readers see a DOM mutation.
    liveAnnouncer.announce('No playlists match "abc".', { politeness: 'polite' });
    expect(liveAnnouncer.politeMessage).toBe('');

    vi.runAllTimers();
    expect(liveAnnouncer.politeMessage).toBe('No playlists match "abc".');
  });

  it('cancels a pending repeat nudge if a newer message arrives first', () => {
    liveAnnouncer.announce('Failed to load wishlist', { politeness: 'assertive' });
    liveAnnouncer.announce('Failed to load wishlist', { politeness: 'assertive' });
    expect(liveAnnouncer.assertiveMessage).toBe('');

    liveAnnouncer.announce('Connection restored', { politeness: 'assertive' });
    expect(liveAnnouncer.assertiveMessage).toBe('Connection restored');

    vi.runAllTimers();
    expect(liveAnnouncer.assertiveMessage).toBe('Connection restored');
  });

  it('clears individual or all lanes without errors', () => {
    liveAnnouncer.announce('Polite note', { politeness: 'polite' });
    liveAnnouncer.announce('Urgent error', { politeness: 'assertive' });

    liveAnnouncer.clear('polite');
    expect(liveAnnouncer.politeMessage).toBe('');
    expect(liveAnnouncer.assertiveMessage).toBe('Urgent error');

    liveAnnouncer.clear();
    expect(liveAnnouncer.assertiveMessage).toBe('');
  });
});

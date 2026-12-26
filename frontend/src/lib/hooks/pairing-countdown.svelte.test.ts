import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  formatCountdown,
  formatExpiryTime,
  usePairingCountdown,
  type PairingCountdown
} from './pairing-countdown.svelte.ts';

describe('pairing countdown formatting helpers', () => {
  it('formats remaining seconds as M:SS and clamps negative values to 0:00', () => {
    expect(formatCountdown(300)).toBe('5:00');
    expect(formatCountdown(65)).toBe('1:05');
    expect(formatCountdown(9)).toBe('0:09');
    expect(formatCountdown(0)).toBe('0:00');
    expect(formatCountdown(-5)).toBe('0:00');
  });

  it('formats a static expiry timestamp', () => {
    const formatted = formatExpiryTime(Date.UTC(2026, 0, 1, 14, 5, 0));
    expect(formatted).toMatch(/\d{1,2}:\d{2}/);
  });
});

describe('usePairingCountdown', () => {
  const baseTime = new Date('2026-01-01T12:00:00Z');

  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(baseTime);
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
    vi.useRealTimers();
  });

  it('emits only ready, 60s, 30s polite milestones and one assertive expiration over a 300s countdown', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    const onExpire = vi.fn();
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'quick-connect',
        channel: 'quick-connect-countdown',
        onExpire
      });
    });

    countdown.start(300);
    flushSync();

    expect(countdown.remainingSeconds).toBe(300);
    expect(countdown.formattedRemaining).toBe('5:00');
    expect(countdown.expired).toBe(false);
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith(
      '6-digit Quick Connect code ready. Valid for 5 minutes.',
      { politeness: 'polite', channel: 'quick-connect-countdown' }
    );

    // Advance 239 seconds (remaining: 61s) — zero per-second announcements.
    vi.advanceTimersByTime(239_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(61);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // At 240s elapsed (remaining: 60s) — 1 minute remaining milestone fires once.
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(60);
    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Quick Connect code expires in 1 minute.', {
      politeness: 'polite',
      channel: 'quick-connect-countdown'
    });

    // Advance 29 seconds (remaining: 31s) — still silent.
    vi.advanceTimersByTime(29_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(31);
    expect(announceSpy).toHaveBeenCalledTimes(2);

    // At 270s elapsed (remaining: 30s) — 30 seconds remaining milestone fires once.
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(30);
    expect(announceSpy).toHaveBeenCalledTimes(3);
    expect(announceSpy).toHaveBeenLastCalledWith('Quick Connect code expires in 30 seconds.', {
      politeness: 'polite',
      channel: 'quick-connect-countdown'
    });

    // Advance 29 seconds (remaining: 1s) — still silent.
    vi.advanceTimersByTime(29_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(1);
    expect(announceSpy).toHaveBeenCalledTimes(3);
    expect(onExpire).not.toHaveBeenCalled();

    // At 300s elapsed (remaining: 0s) — assertive expiration fires once.
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(0);
    expect(countdown.expired).toBe(true);
    expect(onExpire).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenCalledTimes(4);
    expect(announceSpy).toHaveBeenLastCalledWith(
      'This 6-digit code has expired. Request a fresh code to try again.',
      { politeness: 'assertive', channel: 'quick-connect-countdown' }
    );

    // Advancing further after expiry emits nothing else.
    vi.advanceTimersByTime(30_000);
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(4);
    expect(onExpire).toHaveBeenCalledTimes(1);

    cleanup();
  });

  it('handles background-tab timer throttling that skips exact milestone seconds without missing or spamming', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'pairing-qr',
        channel: 'mobile-pairing-countdown'
      });
    });

    countdown.start(300);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // Simulate background tab sleeping from 300s remaining to 56s remaining (skipping 60s).
    vi.setSystemTime(baseTime.getTime() + 244_000);
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(55);
    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Pairing QR code expires in 1 minute.', {
      politeness: 'polite',
      channel: 'mobile-pairing-countdown'
    });

    // Simulate another throttled sleep directly to 24s remaining (skipping 30s).
    vi.setSystemTime(baseTime.getTime() + 276_000);
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(23);
    expect(announceSpy).toHaveBeenCalledTimes(3);
    expect(announceSpy).toHaveBeenLastCalledWith('Pairing QR code expires in 30 seconds.', {
      politeness: 'polite',
      channel: 'mobile-pairing-countdown'
    });

    // Simulate sleeping past expiry (remaining: 0s).
    vi.setSystemTime(baseTime.getTime() + 315_000);
    vi.advanceTimersByTime(1_000);
    flushSync();
    expect(countdown.expired).toBe(true);
    expect(announceSpy).toHaveBeenCalledTimes(4);
    expect(announceSpy).toHaveBeenLastCalledWith(
      'This pairing QR code has expired. Generate a new one.',
      { politeness: 'assertive', channel: 'mobile-pairing-countdown' }
    );

    cleanup();
  });

  it('skips stale 60s milestone when a throttled tab wakes directly under 30s', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'pairing-qr',
        channel: 'mobile-pairing-countdown'
      });
    });

    countdown.start(300);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // Jump straight from 300s to 20s remaining.
    vi.setSystemTime(baseTime.getTime() + 280_000);
    vi.advanceTimersByTime(1_000);
    flushSync();

    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Pairing QR code expires in 30 seconds.', {
      politeness: 'polite',
      channel: 'mobile-pairing-countdown'
    });

    cleanup();
  });

  it('resets milestone tracking cleanly on code regeneration and cancels timers on unmount', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'pairing-qr',
        channel: 'mobile-pairing-countdown'
      });
    });

    countdown.start(300);
    vi.advanceTimersByTime(270_000);
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(3); // ready, 1m, 30s

    // Regenerate a new code before the first expires.
    countdown.start(300);
    flushSync();
    expect(countdown.remainingSeconds).toBe(300);
    expect(countdown.expired).toBe(false);
    expect(announceSpy).toHaveBeenCalledTimes(4);
    expect(announceSpy).toHaveBeenLastCalledWith('Pairing QR code ready. Valid for 5 minutes.', {
      politeness: 'polite',
      channel: 'mobile-pairing-countdown'
    });

    // Advancing 30s should NOT expire (old timer was cancelled).
    vi.advanceTimersByTime(30_000);
    flushSync();
    expect(countdown.expired).toBe(false);
    expect(announceSpy).toHaveBeenCalledTimes(4);

    // Advancing to 60s remaining on the new code fires the 1-minute milestone again.
    vi.advanceTimersByTime(210_000);
    flushSync();
    expect(countdown.remainingSeconds).toBe(60);
    expect(announceSpy).toHaveBeenCalledTimes(5);
    expect(announceSpy).toHaveBeenLastCalledWith('Pairing QR code expires in 1 minute.', {
      politeness: 'polite',
      channel: 'mobile-pairing-countdown'
    });

    // Unmount cancels the active interval so no 30s or expired announcements fire.
    cleanup();
    vi.advanceTimersByTime(120_000);
    expect(announceSpy).toHaveBeenCalledTimes(5);
  });

  it('supports pausing the visual countdown to show a static expiry time without stopping expiry', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    const onExpire = vi.fn();
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'quick-connect',
        channel: 'quick-connect-countdown',
        onExpire
      });
    });

    countdown.start(300);
    expect(countdown.paused).toBe(false);
    expect(countdown.formattedExpiryTime).toMatch(/\d{1,2}:\d{2}/);

    countdown.togglePaused();
    flushSync();
    expect(countdown.paused).toBe(true);

    // Expiry still triggers on schedule while visual ticking is paused.
    vi.advanceTimersByTime(300_000);
    flushSync();
    expect(countdown.expired).toBe(true);
    expect(onExpire).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith(
      'This 6-digit code has expired. Request a fresh code to try again.',
      { politeness: 'assertive', channel: 'quick-connect-countdown' }
    );

    cleanup();
  });

  it('deduplicates assertive expiration announcements when expire() is called explicitly', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let countdown!: PairingCountdown;

    const cleanup = $effect.root(() => {
      countdown = usePairingCountdown({
        kind: 'quick-connect',
        channel: 'quick-connect-countdown'
      });
    });

    countdown.start(300);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // Server reports expired before local clock reaches 0.
    countdown.expire();
    countdown.expire();
    vi.advanceTimersByTime(300_000);
    flushSync();

    expect(countdown.expired).toBe(true);
    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith(
      'This 6-digit code has expired. Request a fresh code to try again.',
      { politeness: 'assertive', channel: 'quick-connect-countdown' }
    );

    cleanup();
  });
});

describe('pairing countdown live-region decoupling', () => {
  const mobilePairingPath = resolve(
    import.meta.dirname,
    '../components/settings/MobilePairingCard.svelte'
  );
  const quickConnectPath = resolve(
    import.meta.dirname,
    '../../routes/auth/quick-connect/+page.svelte'
  );

  it('keeps role="status" and aria-live off countdown paragraphs and avoids duplicate expired alerts', () => {
    const mobileSource = readFileSync(mobilePairingPath, 'utf8');
    const quickConnectSource = readFileSync(quickConnectPath, 'utf8');

    // Neither countdown paragraph should have role="status" or aria-live.
    expect(mobileSource).not.toMatch(/<p[^>]*(?:role="status"|aria-live=)[^>]*>[\s\S]*?Expires/);
    expect(quickConnectSource).not.toMatch(
      /<p[^>]*(?:role="status"|aria-live=)[^>]*>[\s\S]*?Expires/
    );

    // Both components use the shared countdown composable on their dedicated channels.
    expect(mobileSource).toContain("channel: 'mobile-pairing-countdown'");
    expect(quickConnectSource).toContain("channel: 'quick-connect-countdown'");

    // Both components deduplicate expired alerts when liveAnnouncer handles expiration.
    expect(mobileSource).toContain('<StatusLine tone="error" role={null}>');
    expect(quickConnectSource).toContain("role={phase === 'expired' ? undefined : 'alert'}");
  });
});

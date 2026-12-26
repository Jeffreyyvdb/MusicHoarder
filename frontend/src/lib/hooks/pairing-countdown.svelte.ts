import { pairingCountdownAnnouncement, type PairingCodeKind } from '#lib/announcements.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

const ONE_MINUTE_SECONDS = 60;
const THIRTY_SECONDS = 30;

export type PairingCountdownOptions = {
  /** Code kind used to format milestone announcements. */
  kind: PairingCodeKind;
  /** Dedicated channel key passed to `liveAnnouncer.announce`. */
  channel: string;
  /** Optional callback invoked once when the active countdown expires. */
  onExpire?: () => void;
};

export type PairingCountdown = {
  readonly expiresAtMs: number | null;
  readonly remainingSeconds: number;
  readonly expired: boolean;
  readonly paused: boolean;
  readonly formattedRemaining: string;
  readonly formattedExpiryTime: string;
  start: (ttlSeconds: number) => void;
  expire: () => void;
  stop: () => void;
  togglePaused: () => void;
  setPaused: (paused: boolean) => void;
};

export function formatCountdown(seconds: number): string {
  const safe = Math.max(0, Math.floor(seconds));
  const mins = Math.floor(safe / 60);
  const secs = safe % 60;
  return `${mins}:${secs.toString().padStart(2, '0')}`;
}

export function formatExpiryTime(expiresAtMs: number): string {
  return new Date(expiresAtMs).toLocaleTimeString([], {
    hour: '2-digit',
    minute: '2-digit'
  });
}

/**
 * Shared Svelte 5 countdown composable for mobile pairing QR codes and Quick Connect codes.
 *
 * - Keeps the visual countdown decoupled from DOM live regions (WCAG 2.2 SC 4.1.3).
 * - Routes discrete milestones (`ready`, 1 minute remaining, 30 seconds remaining, assertive
 *   `expired`) through the persistent root `liveAnnouncer` on a dedicated channel.
 * - Evaluates thresholds with `<=` comparisons from most urgent to least urgent so background
 *   tab `setInterval` throttling never skips or spams milestones.
 * - Supports pausing the ticking visual display to show a static expiry timestamp
 *   (`Expires at HH:MM`, WCAG 2.2 SC 2.2.2 / Technique G186) without interrupting expiry tracking.
 */
export function usePairingCountdown(options: PairingCountdownOptions): PairingCountdown {
  let expiresAtMs = $state<number | null>(null);
  let remainingSeconds = $state(0);
  let paused = $state(false);

  let timer: ReturnType<typeof setInterval> | null = null;
  let announcedOneMinute = false;
  let announcedThirtySeconds = false;
  let announcedExpired = false;

  const expired = $derived(expiresAtMs !== null && remainingSeconds <= 0);
  const formattedRemaining = $derived(formatCountdown(remainingSeconds));
  const formattedExpiryTime = $derived(expiresAtMs !== null ? formatExpiryTime(expiresAtMs) : '');

  function clearTimer(): void {
    if (timer !== null) {
      clearInterval(timer);
      timer = null;
    }
  }

  function resetMilestones(): void {
    announcedOneMinute = false;
    announcedThirtySeconds = false;
    announcedExpired = false;
  }

  function announceExpiredOnce(triggerCallback: boolean): void {
    clearTimer();
    remainingSeconds = 0;
    announcedOneMinute = true;
    announcedThirtySeconds = true;
    if (!announcedExpired) {
      announcedExpired = true;
      liveAnnouncer.announce(pairingCountdownAnnouncement(options.kind, 'expired'), {
        politeness: 'assertive',
        channel: options.channel
      });
      if (triggerCallback) {
        options.onExpire?.();
      }
    }
  }

  function tick(): void {
    if (expiresAtMs === null) {
      clearTimer();
      return;
    }
    const left = Math.max(0, Math.ceil((expiresAtMs - Date.now()) / 1000));
    remainingSeconds = left;

    if (left <= 0) {
      announceExpiredOnce(true);
      return;
    }

    if (left <= THIRTY_SECONDS && !announcedThirtySeconds) {
      announcedOneMinute = true;
      announcedThirtySeconds = true;
      liveAnnouncer.announce(pairingCountdownAnnouncement(options.kind, 'thirty-seconds'), {
        politeness: 'polite',
        channel: options.channel
      });
      return;
    }

    if (left <= ONE_MINUTE_SECONDS && !announcedOneMinute) {
      announcedOneMinute = true;
      liveAnnouncer.announce(pairingCountdownAnnouncement(options.kind, 'one-minute'), {
        politeness: 'polite',
        channel: options.channel
      });
    }
  }

  function start(ttlSeconds: number): void {
    clearTimer();
    resetMilestones();

    const now = Date.now();
    // By this device's own clock, which need not agree with the server's.
    expiresAtMs = now + ttlSeconds * 1000;
    const left = Math.max(0, Math.ceil((expiresAtMs - now) / 1000));
    remainingSeconds = left;

    if (left <= 0) {
      announceExpiredOnce(true);
      return;
    }

    // If a short TTL starts at or below a milestone threshold, skip that redundant milestone
    // so the initial "ready" announcement isn't immediately followed by a duplicate warning.
    if (left <= ONE_MINUTE_SECONDS) announcedOneMinute = true;
    if (left <= THIRTY_SECONDS) announcedThirtySeconds = true;

    liveAnnouncer.announce(pairingCountdownAnnouncement(options.kind, 'ready', ttlSeconds), {
      politeness: 'polite',
      channel: options.channel
    });

    // oxlint-disable-next-line local/no-bare-poll -- 1s local countdown display, not a network poll
    timer = setInterval(tick, 1000);
  }

  function expire(): void {
    if (expiresAtMs === null) {
      expiresAtMs = Date.now();
    }
    announceExpiredOnce(false);
  }

  function stop(): void {
    clearTimer();
    resetMilestones();
    expiresAtMs = null;
    remainingSeconds = 0;
  }

  function togglePaused(): void {
    paused = !paused;
  }

  function setPaused(value: boolean): void {
    paused = value;
  }

  try {
    $effect(() => () => clearTimer());
  } catch (err) {
    // Vitest compiles this module in client mode (for $effect.root unit tests) while SSR component
    // tests render .svelte callers in server mode without a client effect root; treat SSR as a no-op.
    if (!(err instanceof Error && err.message.includes('effect_orphan'))) {
      throw err;
    }
  }

  return {
    get expiresAtMs() {
      return expiresAtMs;
    },
    get remainingSeconds() {
      return remainingSeconds;
    },
    get expired() {
      return expired;
    },
    get paused() {
      return paused;
    },
    get formattedRemaining() {
      return formattedRemaining;
    },
    get formattedExpiryTime() {
      return formattedExpiryTime;
    },
    start,
    expire,
    stop,
    togglePaused,
    setPaused
  };
}

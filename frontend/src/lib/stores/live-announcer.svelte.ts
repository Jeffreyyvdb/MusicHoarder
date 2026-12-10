import { untrack } from 'svelte';

/**
 * Shared screen-reader live-region store mounted once in the root layout via `<LiveAnnouncer />`.
 *
 * Keeping two persistent, empty `sr-only` regions in the DOM from initial render avoids the
 * mount-before-populate bug (NVDA, JAWS and VoiceOver often ignore text inside newly inserted
 * live nodes) and lets high-frequency surfaces (SSE pipeline updates, real-time chat) throttle
 * announcements on a named channel without flooding speech output.
 */

export type LivePoliteness = 'polite' | 'assertive';

export type AnnounceOptions = {
  /** Which persistent live region to target. Defaults to `'polite'`. */
  politeness?: LivePoliteness;
  /** Optional channel key used with `throttleMs` to rate-limit bursts. */
  channel?: string;
  /** Minimum interval in ms between announcements on `channel`. Omitted or `<= 0` bypasses throttling. */
  throttleMs?: number;
};

let politeMessage = $state('');
let assertiveMessage = $state('');

let politeSeq = 0;
let assertiveSeq = 0;

let politeTimer: ReturnType<typeof setTimeout> | null = null;
let assertiveTimer: ReturnType<typeof setTimeout> | null = null;
let politeRaf: number | null = null;
let assertiveRaf: number | null = null;

const channelLastAt = new Map<string, number>();

function cancelPending(politeness: LivePoliteness): void {
  if (politeness === 'polite') {
    if (politeTimer !== null) {
      clearTimeout(politeTimer);
      politeTimer = null;
    }
    if (politeRaf !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(politeRaf);
      politeRaf = null;
    }
  } else {
    if (assertiveTimer !== null) {
      clearTimeout(assertiveTimer);
      assertiveTimer = null;
    }
    if (assertiveRaf !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(assertiveRaf);
      assertiveRaf = null;
    }
  }
}

function scheduleReinject(politeness: LivePoliteness, seq: number, text: string): void {
  const apply = () => {
    untrack(() => {
      if (politeness === 'polite') {
        politeTimer = null;
        politeRaf = null;
        if (politeSeq === seq) politeMessage = text;
      } else {
        assertiveTimer = null;
        assertiveRaf = null;
        if (assertiveSeq === seq) assertiveMessage = text;
      }
    });
  };

  if (typeof requestAnimationFrame === 'function') {
    const id = requestAnimationFrame(apply);
    if (politeness === 'polite') politeRaf = id;
    else assertiveRaf = id;
  } else {
    const id = setTimeout(apply, 0);
    if (politeness === 'polite') politeTimer = id;
    else assertiveTimer = id;
  }
}

export const liveAnnouncer = {
  get politeMessage(): string {
    return politeMessage;
  },

  get assertiveMessage(): string {
    return assertiveMessage;
  },

  /**
   * Announce a status or alert message to assistive technologies.
   * Returns `true` if the message was accepted, or `false` if ignored (blank or throttled).
   */
  announce(message: string, options: AnnounceOptions = {}): boolean {
    const text = message.trim();
    if (!text) return false;

    const politeness: LivePoliteness = options.politeness ?? 'polite';
    const { channel, throttleMs } = options;

    if (channel) {
      const now = Date.now();
      const last = channelLastAt.get(channel);
      if (throttleMs != null && throttleMs > 0 && last != null && now - last < throttleMs) {
        return false;
      }
      channelLastAt.set(channel, now);
    }

    // Untracked: callers frequently invoke announce() from $effect blocks; reading or writing
    // $state here must not subscribe the caller's effect to the live-region text.
    untrack(() => {
      cancelPending(politeness);
      if (politeness === 'polite') {
        const seq = ++politeSeq;
        if (politeMessage === text) {
          politeMessage = '';
          scheduleReinject('polite', seq, text);
        } else {
          politeMessage = text;
        }
      } else {
        const seq = ++assertiveSeq;
        if (assertiveMessage === text) {
          assertiveMessage = '';
          scheduleReinject('assertive', seq, text);
        } else {
          assertiveMessage = text;
        }
      }
    });

    return true;
  },

  /** Clear one or both live regions without resetting channel throttle history. */
  clear(politeness?: LivePoliteness): void {
    untrack(() => {
      if (!politeness || politeness === 'polite') {
        cancelPending('polite');
        politeSeq++;
        politeMessage = '';
      }
      if (!politeness || politeness === 'assertive') {
        cancelPending('assertive');
        assertiveSeq++;
        assertiveMessage = '';
      }
    });
  },

  /** Reset all messages, pending nudges, and channel throttle timestamps (for test isolation). */
  reset(): void {
    this.clear();
    channelLastAt.clear();
  }
};

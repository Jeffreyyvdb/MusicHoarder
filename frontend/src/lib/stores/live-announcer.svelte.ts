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

class LiveRegion {
  message = $state('');
  #cancelPending: (() => void) | null = null;

  /** A region ignores text it already holds, so a repeat empties it first and refills it a frame later. */
  show(text: string): void {
    this.#cancel();
    if (this.message !== text) {
      this.message = text;
      return;
    }
    this.message = '';
    const refill = () => {
      this.#cancelPending = null;
      this.message = text;
    };
    if (typeof requestAnimationFrame === 'function') {
      const id = requestAnimationFrame(refill);
      this.#cancelPending = () => cancelAnimationFrame(id);
    } else {
      const id = setTimeout(refill, 0);
      this.#cancelPending = () => clearTimeout(id);
    }
  }

  clear(): void {
    this.#cancel();
    this.message = '';
  }

  #cancel(): void {
    this.#cancelPending?.();
    this.#cancelPending = null;
  }
}

const regions: Record<LivePoliteness, LiveRegion> = {
  polite: new LiveRegion(),
  assertive: new LiveRegion()
};

const channelLastAt = new Map<string, number>();

export const liveAnnouncer = {
  get politeMessage(): string {
    return regions.polite.message;
  },

  get assertiveMessage(): string {
    return regions.assertive.message;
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
    untrack(() => regions[politeness].show(text));

    return true;
  },

  /** Clear one or both live regions without resetting channel throttle history. */
  clear(politeness?: LivePoliteness): void {
    untrack(() => {
      if (politeness !== 'assertive') regions.polite.clear();
      if (politeness !== 'polite') regions.assertive.clear();
    });
  },

  /** Reset all messages, pending nudges, and channel throttle timestamps (for test isolation). */
  reset(): void {
    this.clear();
    channelLastAt.clear();
  }
};

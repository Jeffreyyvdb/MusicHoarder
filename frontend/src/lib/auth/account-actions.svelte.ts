import { signOutAndReset, type SignOutResetOptions } from '#lib/auth/sign-out.ts';
import { switchAccountAndReload } from '#lib/auth/switch-account.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { runMutation } from '#lib/ui-feedback.ts';

type SignOutScope = 'current' | 'all' | null;

let switchingTo = $state<string | null>(null);
let signingOutScope = $state<SignOutScope>(null);

const SWITCH_FALLBACK_ERROR = 'Could not switch accounts. Try again in a moment.';
const SIGN_OUT_FALLBACK_ERROR = 'Could not sign out. Try again in a moment.';
const SIGN_OUT_ALL_FALLBACK_ERROR = 'Could not sign out everywhere. Try again in a moment.';

/**
 * Shared single-flight auth action store for account switching and sign-out across
 * `AccountPanel`, `SettingsV2`, and `ChatsV2`.
 *
 * Centralizing the in-flight lock ensures opening another surface while a switch or sign-out is
 * running reflects the same busy state, blocks duplicate requests, and surfaces failures via both
 * a Retry-enabled Sonner toast and an assertive screen-reader announcement.
 */
export const accountActions = {
  get switchingTo(): string | null {
    return switchingTo;
  },

  get signingOut(): boolean {
    return signingOutScope !== null;
  },

  get signingOutAll(): boolean {
    return signingOutScope === 'all';
  },

  get busy(): boolean {
    return switchingTo !== null || signingOutScope !== null;
  },

  async switchAccountWithFeedback(userId: string): Promise<boolean> {
    if (this.busy) return false;
    switchingTo = userId;
    const outcome = await runMutation(() => switchAccountAndReload(userId), {
      fallbackError: SWITCH_FALLBACK_ERROR,
      retry: () => {
        void this.switchAccountWithFeedback(userId);
      },
      onError: (message) => {
        switchingTo = null;
        liveAnnouncer.announce(message, { politeness: 'assertive' });
      }
    });
    return outcome.ok;
  },

  async signOutWithFeedback(allSessions = false, options?: SignOutResetOptions): Promise<boolean> {
    if (this.busy) return false;
    signingOutScope = allSessions ? 'all' : 'current';
    const outcome = await runMutation(() => signOutAndReset(allSessions, options), {
      fallbackError: allSessions ? SIGN_OUT_ALL_FALLBACK_ERROR : SIGN_OUT_FALLBACK_ERROR,
      retry: () => {
        void this.signOutWithFeedback(allSessions, options);
      },
      onError: (message) => {
        signingOutScope = null;
        liveAnnouncer.announce(message, { politeness: 'assertive' });
      }
    });
    if (outcome.ok && !outcome.value.reloaded) {
      signingOutScope = null;
    }
    return outcome.ok;
  },

  /** Reset in-flight flags (for test isolation). */
  reset(): void {
    switchingTo = null;
    signingOutScope = null;
  }
};

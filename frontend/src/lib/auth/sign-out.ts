/**
 * Single sign-out entry point shared by every "log out" affordance
 * (sidebar button, settings). It must clear all user-scoped client state
 * *before* navigating to `/login`, because the `(app)` route group runs with
 * SSR off — its stores are module singletons that survive a logout → login in
 * the same tab. Leaving them populated lets the next user briefly see the
 * previous session's data (e.g. the demo account's albums after switching to a
 * real account). `refreshAll` only re-runs server `load`s; it does not touch
 * these client stores, so we reset them by hand here.
 */

import { goto } from '$app/navigation';
import { resetFolderCovers, resetGrantors, resetTrackLyrics, signOut } from '#lib/api-client.ts';
import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';
import { playerStore } from '#lib/stores/player.svelte.ts';
import { playbackSync } from '#lib/stores/playback-sync.svelte.ts';
import { signOutPrompt } from '#lib/stores/sign-out-prompt.svelte.ts';
import { chatStore } from '#lib/stores/chat.svelte.ts';
import { forgetPushOnSignOut } from '#lib/push/web-push.ts';
import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
import { clearNativeSkips } from '#lib/native/skips.ts';
import { clearWidgets } from '#lib/native/widgets.ts';
import { deviceAccounts } from '#lib/auth/device-accounts.svelte.ts';

export interface SignOutResetOptions {
  /**
   * Runs only after the server confirms sign-out and local stores are reset, right before
   * soft-navigating to `/login`. Callers use this to drop module-level caches without clearing
   * them prematurely when `/api/auth/logout` fails.
   */
  onBeforeNavigate?: () => void;
}

/** Asks first when music is kept on this phone; keeping it leaves the account signed in. */
export async function signOutAndReset(
  allSessions = false,
  options?: SignOutResetOptions
): Promise<{ reloaded: boolean }> {
  // Hours of downloading, perhaps minutes before a flight: never gone on one stray tap.
  const kept = downloadsStore.library.songs.size;
  if (kept > 0 && !(await signOutPrompt.ask(kept))) return { reloaded: false };
  // While the session still stands: this account's chat notifications stop arriving here.
  await forgetPushOnSignOut();
  const { fallback } = await signOut(allSessions);
  // At once, on either exit: a change still on its way must not carry on as the next account.
  catalogAdds.reset();
  // Before either exit below: a home screen must not keep the last track of an account that left.
  await clearWidgets();
  await clearNativeSkips();
  await downloadsStore.forget();
  if (fallback) {
    // The server promoted a parked account. A hard reload (not `goto`) resets every module
    // singleton for the new identity — same reasoning as `switch-account.ts`.
    location.assign(APP_HOME);
    return { reloaded: true };
  }
  // Drop cached user data so it can't leak into the next session — including who shared what,
  // or the next account would briefly see the previous one's "Shared by …" attribution.
  songsStore.reset();
  playlistsStore.reset();
  playbackSync.stop(); // before the player stops, so stopping is not reported as this device's news
  playerStore.stop();
  chatStore.stop();
  resetGrantors();
  resetFolderCovers();
  resetTrackLyrics();
  deviceAccounts.reset();
  options?.onBeforeNavigate?.();
  await goto('/login', { refreshAll: true });
  return { reloaded: false };
}

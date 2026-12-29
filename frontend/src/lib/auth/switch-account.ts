/**
 * Switches the active account and hard-reloads into the app. A full page load (not `goto`) is
 * deliberate: the `(app)` group runs with SSR off, so its stores — `songsStore`, `playerStore`,
 * and the grantor lookup behind the "Shared by …" attribution — are module state that survives
 * soft navigations. Switching the user identity in place is exactly the leak class documented in
 * `sign-out.ts`; the reload resets every singleton and re-runs the server guard, which bounces a
 * non-admin off any administration path.
 */

import { switchAccount } from '#lib/api-client.ts';
import { APP_HOME } from '#lib/app-home.ts';
import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
import { clearNativeSkips } from '#lib/native/skips.ts';
import { clearWidgets } from '#lib/native/widgets.ts';

export async function switchAccountAndReload(userId: string): Promise<void> {
  const switched = await switchAccount(userId);
  if (switched) {
    // Before the reload: a change still on its way must not carry on as the new account.
    catalogAdds.reset();
    await clearWidgets();
    await clearNativeSkips();
    location.assign(APP_HOME);
  } else {
    // The parked session died since the list was rendered; the server pruned it. Reload so the
    // account list self-heals.
    location.reload();
  }
}

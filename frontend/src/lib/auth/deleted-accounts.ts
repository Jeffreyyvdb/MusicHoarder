/**
 * Removes the songs this phone keeps for accounts that have been deleted (iPhone app only).
 *
 * The server names an account only to a device that still holds the signed cookie of a session that
 * was running when the account was deleted. Nothing else counts as proof: an expired session, a
 * server that is down and a Wi-Fi sign-in page all leave the songs alone.
 */

import { downloadsPlugin } from '#lib/native/downloads.ts';
import { dropNativeSkips } from '#lib/native/skips.ts';
import { clearWidgets } from '#lib/native/widgets.ts';
import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

/** Accounts already removed here: the server goes on naming them for as long as the cookie lasts. */
const REMOVED_KEY = 'mh:removed-accounts';

function readRemoved(): string[] {
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(REMOVED_KEY) ?? '[]');
    return Array.isArray(saved) ? saved.filter((id) => typeof id === 'string') : [];
  } catch {
    return [];
  }
}

async function fetchDeletedAccounts(): Promise<string[]> {
  try {
    const response = await fetch('/api/mh/api/auth/deleted-accounts', { cache: 'no-store' });
    if (response.status !== 200) return [];
    const body = (await response.json()) as { accountIds?: unknown } | null;
    const ids = body?.accountIds;
    return Array.isArray(ids) ? ids.filter((id) => typeof id === 'string' && id !== '') : [];
  } catch {
    return [];
  }
}

/** `signedInAs`: the account whose downloads this phone shows afterwards, or null when signed out. */
export async function removeDeletedAccounts(signedInAs: string | null): Promise<void> {
  if (!downloadsPlugin()) return;
  const removed = readRemoved();
  const gone = (await fetchDeletedAccounts()).filter(
    (id) => id !== signedInAs && !removed.includes(id)
  );
  if (gone.length === 0) return;
  for (const id of gone) {
    try {
      await downloadsStore.removeAccount(id);
      await dropNativeSkips(id);
      removed.push(id);
      localStorage.setItem(REMOVED_KEY, JSON.stringify(removed));
    } catch {
      // Tried again the next time the app starts.
    }
  }
  if (signedInAs) {
    await downloadsStore.open(signedInAs);
    return;
  }
  await clearWidgets();
}

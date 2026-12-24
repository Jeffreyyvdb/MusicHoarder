/**
 * Removes the songs this phone keeps for accounts that have been deleted.
 *
 * The phone asks about the accounts it keeps music for, signed in or not, and the server names the
 * deleted ones. Nothing else counts as proof: an expired session, a server that is down and a Wi-Fi
 * sign-in page all leave the songs alone.
 */

import { downloadsPlugin } from '#lib/native/downloads.ts';
import { forgetPhoneAccount, phoneAccounts } from '#lib/native/phone-accounts.ts';
import { dropNativeSkips } from '#lib/native/skips.ts';
import { clearWidgets } from '#lib/native/widgets.ts';
import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

/** The most the server answers for at once. */
const MAX_ASKED = 20;

/**
 * The account the app itself has open. A phone that was last signed in before the page remembered
 * accounts knows it only from here.
 */
async function openAccount(): Promise<string | null> {
  try {
    const library = (await downloadsPlugin()?.call('library')) as { owner?: unknown } | null;
    const prefix = `${location.origin}|`;
    const owner = library?.owner;
    return typeof owner === 'string' && owner.startsWith(prefix)
      ? owner.slice(prefix.length) || null
      : null;
  } catch {
    return null;
  }
}

async function deletedAmong(ids: string[]): Promise<string[]> {
  if (ids.length === 0) return [];
  try {
    const query = new URLSearchParams(ids.map((id) => ['id', id]));
    const response = await fetch(`/api/mh/api/auth/deleted-accounts?${query}`, {
      cache: 'no-store'
    });
    if (response.status !== 200) return [];
    const body = (await response.json()) as { accountIds?: unknown } | null;
    const named: unknown[] = Array.isArray(body?.accountIds) ? body.accountIds : [];
    return ids.filter((id) => named.includes(id));
  } catch {
    return [];
  }
}

/** `signedInAs`: the account whose downloads this phone shows afterwards, or null when signed out. */
export async function removeDeletedAccounts(signedInAs: string | null): Promise<void> {
  if (!downloadsPlugin()) return;
  const open = signedInAs ? null : await openAccount();
  const kept = new Set([...phoneAccounts(), ...(open ? [open] : [])]);
  if (signedInAs) kept.delete(signedInAs);
  const gone = await deletedAmong([...kept].slice(-MAX_ASKED));
  if (gone.length === 0) return;
  for (const id of gone) {
    try {
      await downloadsStore.removeAccount(id);
      await dropNativeSkips(id);
      forgetPhoneAccount(id);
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

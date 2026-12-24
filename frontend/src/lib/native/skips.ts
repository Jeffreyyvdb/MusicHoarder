/**
 * The page's side of the app shell's skip outbox (`NativeAudio` plugin, `mobile/plugin`). One
 * protocol with the two native implementations: add methods and fields, never rename or remove.
 *
 * While the page sleeps, the device's player carries a lock-screen Next out itself, and writes the
 * skip to a file of its own. The page collects those here whenever it runs: read them, put them in
 * the web outbox under the same ids, then tell the device which ones to forget. A crash between
 * the steps repeats an id, which the server counts once.
 */

import { adoptSkips, skipAccount, type SkipEntry } from '#lib/skip-outbox.ts';
import { hasMethod, nativePlugin, type NativePlugin } from './shell.ts';

const PLUGIN = 'NativeAudio';

function pluginWith(...methods: string[]): NativePlugin | null {
  return methods.every((method) => hasMethod(PLUGIN, method)) ? nativePlugin(PLUGIN) : null;
}

/** The boundary: an entry as the device stored it, with the account it was recorded for. */
export function parseNativeSkip(raw: unknown): { accountId: string; entry: SkipEntry } | null {
  if (typeof raw !== 'object' || raw === null) return null;
  const { id, songId, accountId, skippedAtMs, positionSeconds, source } = raw as Record<
    string,
    unknown
  >;
  if (typeof id !== 'string' || id === '') return null;
  if (typeof accountId !== 'string' || accountId === '') return null;
  if (typeof songId !== 'number' || !Number.isInteger(songId)) return null;
  if (typeof skippedAtMs !== 'number') return null;
  const at = new Date(skippedAtMs);
  if (Number.isNaN(at.getTime())) return null;
  const heard =
    typeof positionSeconds === 'number' && Number.isFinite(positionSeconds) && positionSeconds >= 0;
  return {
    accountId,
    entry: {
      id,
      songId,
      skippedAtUtc: at.toISOString(),
      positionSeconds: heard ? positionSeconds : null,
      source: source === 'widget' ? 'widget' : 'system'
    }
  };
}

let draining = false;

export async function drainNativeSkips(): Promise<void> {
  const plugin = pluginWith('pendingSkips', 'clearSkips');
  if (!plugin || draining) return;
  draining = true;
  try {
    const answer = (await plugin.call('pendingSkips')) as { skips?: unknown } | null;
    const stored: unknown[] = Array.isArray(answer?.skips) ? answer.skips : [];
    const account = skipAccount();
    const mine: SkipEntry[] = [];
    const ids: string[] = [];
    for (const raw of stored) {
      const parsed = parseNativeSkip(raw);
      const id = (raw as { id?: unknown } | null)?.id;
      // Another account's skips stay on the device until that account is back here.
      if (parsed !== null && parsed.accountId !== account) continue;
      if (parsed !== null) mine.push(parsed.entry);
      if (typeof id === 'string') ids.push(id);
    }
    if (mine.length > 0 && !(await adoptSkips(mine))) return;
    if (ids.length > 0) await plugin.call('clearSkips', { ids });
  } catch {
    // Still on the device: the next wake-up asks again.
  } finally {
    draining = false;
  }
}

export function watchNativeSkips(): () => void {
  if (!pluginWith('pendingSkips', 'clearSkips')) return () => {};
  const onVisibility = () => {
    if (document.visibilityState === 'visible') void drainNativeSkips();
  };
  document.addEventListener('visibilitychange', onVisibility);
  void drainNativeSkips();
  return () => document.removeEventListener('visibilitychange', onVisibility);
}

/** Forgets the skips of one account and leaves those of the others on this device. */
export async function dropNativeSkips(accountId: string): Promise<void> {
  const plugin = pluginWith('pendingSkips', 'clearSkips');
  if (!plugin) return;
  const answer = (await plugin.call('pendingSkips')) as { skips?: unknown } | null;
  const stored: unknown[] = Array.isArray(answer?.skips) ? answer.skips : [];
  const ids = stored
    .map(parseNativeSkip)
    .filter((skip) => skip?.accountId === accountId)
    .map((skip) => skip!.entry.id);
  if (ids.length > 0) await plugin.call('clearSkips', { ids });
}

export async function clearNativeSkips(): Promise<void> {
  try {
    await pluginWith('forgetSkips')?.call('forgetSkips');
  } catch {
    // The app is going away anyway.
  }
}

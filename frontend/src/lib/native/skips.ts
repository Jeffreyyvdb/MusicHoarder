/**
 * The page's side of the app shell's skip outbox (`NativeAudio` plugin, `mobile/plugin`). One
 * protocol with the two native implementations: add methods and fields, never rename or remove.
 *
 * While the page sleeps, the device's player carries a lock-screen Next out itself, and writes the
 * skip to a file of its own. The page collects those here whenever it runs: read them, put them in
 * the web outbox under the same ids, then tell the device which ones to forget. A crash between
 * the steps repeats an id, which the server counts once.
 *
 * Everything is a no-op in a browser and in a shell build from before the outbox.
 */

import { appendSkips, type SkipEntry } from '#lib/skip-outbox.ts';
import { hasMethod, nativePlugin, type NativePlugin } from './shell.ts';

const PLUGIN = 'NativeAudio';

/** The plugin, when this build has every one of `methods`; a missing one would never answer. */
function pluginWith(...methods: string[]): NativePlugin | null {
  return methods.every((method) => hasMethod(PLUGIN, method)) ? nativePlugin(PLUGIN) : null;
}

/** The boundary: an entry as the device stored it, or null when it is not one. */
export function parseNativeSkip(raw: unknown): SkipEntry | null {
  if (typeof raw !== 'object' || raw === null) return null;
  const { id, songId, skippedAtMs, positionSeconds, source } = raw as Record<string, unknown>;
  if (typeof id !== 'string' || id === '') return null;
  if (typeof songId !== 'number' || !Number.isInteger(songId)) return null;
  if (typeof skippedAtMs !== 'number') return null;
  const at = new Date(skippedAtMs);
  if (Number.isNaN(at.getTime())) return null;
  const heard =
    typeof positionSeconds === 'number' && Number.isFinite(positionSeconds) && positionSeconds >= 0;
  return {
    id,
    songId,
    skippedAtUtc: at.toISOString(),
    positionSeconds: heard ? positionSeconds : null,
    source: source === 'widget' ? 'widget' : 'system'
  };
}

let draining = false;

/** Move the device's skips into the web outbox. */
export async function drainNativeSkips(): Promise<void> {
  const plugin = pluginWith('pendingSkips', 'clearSkips');
  if (!plugin || draining) return;
  draining = true;
  try {
    const answer = (await plugin.call('pendingSkips')) as { skips?: unknown } | null;
    const stored: unknown[] = Array.isArray(answer?.skips) ? answer.skips : [];
    const entries = stored.map(parseNativeSkip).filter((entry) => entry !== null);
    if (entries.length > 0 && !(await appendSkips(entries))) return;
    // An entry that could not be read goes too, or it would be asked for on every wake-up.
    const ids = stored
      .map((raw) => (raw as { id?: unknown } | null)?.id)
      .filter((id) => typeof id === 'string');
    // Never an empty list: without ids the device forgets everything.
    if (ids.length > 0) await plugin.call('clearSkips', { ids });
  } catch {
    // Still on the device: the next wake-up asks again.
  } finally {
    draining = false;
  }
}

/**
 * Collect the device's skips now and each time the page is shown again, which is when it has
 * slept through some. Returns a stop function.
 */
export function watchNativeSkips(): () => void {
  if (!pluginWith('pendingSkips', 'clearSkips')) return () => {};
  const onVisibility = () => {
    if (document.visibilityState === 'visible') void drainNativeSkips();
  };
  document.addEventListener('visibilitychange', onVisibility);
  void drainNativeSkips();
  return () => document.removeEventListener('visibilitychange', onVisibility);
}

/** The account left (sign-out, account switch): its unsent skips must not reach the next one. */
export async function clearNativeSkips(): Promise<void> {
  try {
    await pluginWith('clearSkips')?.call('clearSkips');
  } catch {
    // The app is going away anyway.
  }
}

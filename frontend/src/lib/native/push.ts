/**
 * The page's side of the iPhone app's notifications (`Push` plugin, `mobile/plugin`). The app is a
 * web view, which has no Web Push, so it registers with Apple's push service (APNs) instead and
 * the server sends to its device token. One protocol with the native side (`PushPlugin.swift`):
 * add methods and fields, never rename or remove.
 *
 * Android has no `Push` plugin, and neither does an iOS build from before this one: there
 * {@link nativePushChannel} is null and the page falls back to Web Push, which a web view lacks,
 * so notifications read as unsupported.
 */

import { fetchPushConfig, removePushDevice, savePushDevice } from '#lib/api-client.ts';
import type { PushChannel, PushState } from '#lib/push/channel.ts';
import { appPathname, hasMethod, nativePlugin, type NativePlugin } from './shell.ts';

type Permission = 'granted' | 'denied' | 'prompt';

interface Registration {
  permission: Permission;
  token: string | null;
  environment: 'production' | 'development';
  bundleId: string | null;
}

/**
 * The device token this app last registered. One app has one token however many accounts sign in
 * to it, so it is kept apart from any account: signing out can then remove it from the server
 * without registering again.
 */
const TOKEN_KEY = 'mh:push:apns-token';

function storedToken(): string | null {
  try {
    return localStorage.getItem(TOKEN_KEY);
  } catch {
    return null;
  }
}

function storeToken(token: string): void {
  try {
    localStorage.setItem(TOKEN_KEY, token);
  } catch {
    // Not remembered: the next start registers again, and the server drops a token APNs disowns.
  }
}

function text(value: unknown): string | null {
  return typeof value === 'string' && value.length > 0 ? value : null;
}

/** The boundary: what the app answers is read field by field, never trusted as a shape. */
function readRegistration(raw: unknown): Registration {
  const { permission, token, environment, bundleId } = (raw ?? {}) as Record<string, unknown>;
  return {
    permission: permission === 'granted' || permission === 'denied' ? permission : 'prompt',
    token: text(token),
    environment: environment === 'development' ? 'development' : 'production',
    bundleId: text(bundleId)
  };
}

/** Whether the server can notify this build of the app: APNs delivers to one bundle id only. */
async function serverReaches(bundleId: string | null): Promise<boolean> {
  const config = await fetchPushConfig();
  return config.apns != null && config.apns.bundleId === bundleId;
}

async function register(plugin: NativePlugin, userId: string): Promise<PushState> {
  const registration = readRegistration(await plugin.call('register'));
  if (registration.permission === 'denied') return 'denied';
  if (registration.permission !== 'granted' || !registration.token) return 'off';
  if (!(await serverReaches(registration.bundleId))) return 'unavailable';
  // Kept before the server has it, so a sign-out can always name what to remove.
  storeToken(registration.token);
  await savePushDevice({
    token: registration.token,
    environment: registration.environment,
    bundleId: registration.bundleId ?? '',
    userId
  });
  return 'on';
}

/** The app's push channel, or null where the shell has none (a browser, Android, an older build). */
export function nativePushChannel(): PushChannel | null {
  const plugin = nativePlugin('Push');
  if (!plugin || !hasMethod('Push', 'register')) return null;

  const status = async () => readRegistration(await plugin.call('status'));

  return {
    async state(wanted) {
      const { permission, bundleId } = await status();
      // Before the blocked state: a server that cannot notify the app has nothing to unblock.
      // One that cannot be asked right now reads the same, so the ask is not shown to fail.
      if (!(await serverReaches(bundleId).catch(() => false))) return 'unavailable';
      if (permission === 'denied') return 'denied';
      return wanted && permission === 'granted' && storedToken() ? 'on' : 'off';
    },

    async enable(userId) {
      // Before the system's prompt, which can only be shown once: no point spending it on a
      // server that could not use the answer.
      if (!(await serverReaches((await status()).bundleId))) return 'unavailable';
      return register(plugin, userId);
    },

    async sync(userId) {
      // Registering asks for permission when it was never decided, and a start must not prompt.
      if ((await status()).permission === 'granted') await register(plugin, userId);
    },

    async forget() {
      const token = storedToken();
      if (token) await removePushDevice(token);
    },

    setBadge(count) {
      plugin.call('setBadge', { count: Math.max(0, Math.floor(count)) }).catch(() => {});
    }
  };
}

/**
 * The boundary: a tapped notification's target, which came from outside the page. Taken only as a
 * same-origin path that `allowed` accepts; `userId` names the account it was for, so the page can
 * offer the switch when another one is active (the service worker does the same for Web Push).
 */
export function parseOpened(raw: unknown, allowed: (pathname: string) => boolean): string | null {
  const { url, userId } = (raw ?? {}) as { url?: unknown; userId?: unknown };
  if (typeof url !== 'string') return null;
  const pathname = appPathname(url);
  if (pathname === null || !allowed(pathname)) return null;
  const target = new URL(url, 'http://push.invalid');
  if (typeof userId === 'string' && userId) target.searchParams.set('account', userId);
  return target.pathname + target.search + target.hash;
}

/**
 * Run `open` for each notification the user tapped: asked at once (a cold start the tap caused),
 * when the page becomes visible (a warm start) and on the app's `opened` nudge. The native read is
 * destructive, so the three triggers cannot follow one tap twice. Returns a stop function.
 */
export function onPushOpened(
  open: (path: string) => void,
  allowed: (pathname: string) => boolean
): () => void {
  const plugin = nativePlugin('Push');
  if (!plugin || !hasMethod('Push', 'takeOpened')) return () => {};
  let stopped = false;
  // The bridge offers no way to take a listener off, so a stopped one must not read the mailbox:
  // the read is destructive, and the live subscription would lose the tap.
  const pull = () => {
    if (stopped) return;
    plugin.call('takeOpened').then(
      (answer) => {
        const path = parseOpened(answer, allowed);
        if (path && !stopped) open(path);
      },
      () => {}
    );
  };
  const onVisible = () => {
    if (document.visibilityState === 'visible') pull();
  };
  plugin.listen('opened', pull);
  document.addEventListener('visibilitychange', onVisible);
  pull();
  return () => {
    stopped = true;
    document.removeEventListener('visibilitychange', onVisible);
  };
}

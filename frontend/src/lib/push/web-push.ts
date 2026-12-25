import { fetchPushConfig, removePushSubscription, savePushSubscription } from '#lib/api/push.ts';
import { isInstalledApp } from '#lib/hooks/viewport-insets.svelte.ts';
import { isIosDevice } from '#lib/ios-safari.ts';
import { nativePushChannel } from '#lib/native/push.ts';
import type { PushChannel, PushState, PushStatus } from './channel.ts';

export type { PushState, PushStatus } from './channel.ts';

/**
 * Notifications for chat and new releases: this module turns them on and off for the signed-in
 * account on this device, and keeps the server's copy of the device's registration current.
 *
 * In a browser that is Web Push, which the service worker shows (`src/service-worker/index.ts`).
 * It works in Chrome, Edge, Firefox and Samsung Internet on Android and desktop, Safari on macOS,
 * and on an iPhone or iPad only inside the app added to the Home Screen (iOS 16.4+) — Safari tabs
 * there cannot receive push at all. Asking for permission must happen inside a tap (iOS refuses
 * otherwise), so {@link enablePush} asks first and does its network work after. In the iPhone app
 * it is Apple's push service instead (`native/push.ts`); the functions here are the same for both.
 *
 * One device holds one registration, however many accounts are signed in to it; the server keeps
 * a row per (account, registration). Whether THIS account wants notifications here is remembered
 * per account in localStorage, so switching accounts does not switch them on for the other one by
 * accident.
 */

const PREF_PREFIX = 'mh:push:';
const DISMISS_KEY = 'mh:push-ask-dismissed';

/** Whether this account dismissed the chat notifications prompt on this device. */
export function isPushAskDismissed(userId: string): boolean {
  try {
    return localStorage.getItem(DISMISS_KEY) === userId;
  } catch {
    return false;
  }
}

/** Remember that this account dismissed the chat notifications prompt on this device. */
export function dismissPushAsk(userId: string): void {
  try {
    localStorage.setItem(DISMISS_KEY, userId);
  } catch {
    // asked again next time
  }
}

/** Clear any remembered prompt dismissal for this account on this device. */
export function clearPushAskDismissed(userId: string): void {
  try {
    if (localStorage.getItem(DISMISS_KEY) === userId) {
      localStorage.removeItem(DISMISS_KEY);
    }
  } catch {
    // storage unavailable
  }
}

/** Where to unblock notifications when the browser or phone has denied permission. */
export function pushUnblockHint(inApp: boolean): string {
  return inApp
    ? 'Allow them in Settings → MusicHoarder → Notifications.'
    : 'Allow notifications for this site in your browser’s settings to hear about new messages.';
}

function pref(userId: string): 'on' | 'off' | null {
  try {
    const value = localStorage.getItem(PREF_PREFIX + userId);
    return value === 'on' || value === 'off' ? value : null;
  } catch {
    return null;
  }
}

function setPref(userId: string, value: 'on' | 'off'): void {
  try {
    localStorage.setItem(PREF_PREFIX + userId, value);
  } catch {
    // Not remembered; the server row still decides what is sent.
  }
}

export function pushSupported(): boolean {
  return (
    typeof window !== 'undefined' &&
    'serviceWorker' in navigator &&
    'PushManager' in window &&
    'Notification' in window
  );
}

async function registration(): Promise<ServiceWorkerRegistration | null> {
  if (!('serviceWorker' in navigator)) return null;
  try {
    return await navigator.serviceWorker.ready;
  } catch {
    return null;
  }
}

/** The key as the browser wants it: raw bytes of the uncompressed point. */
export function urlBase64ToBytes(base64url: string): Uint8Array<ArrayBuffer> {
  const padded = base64url + '='.repeat((4 - (base64url.length % 4)) % 4);
  const raw = atob(padded.replace(/-/g, '+').replace(/_/g, '/'));
  const bytes = new Uint8Array(new ArrayBuffer(raw.length));
  for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
  return bytes;
}

function sameKey(a: ArrayBuffer | null | undefined, b: Uint8Array): boolean {
  if (!a) return false;
  const left = new Uint8Array(a);
  return left.length === b.length && left.every((v, i) => v === b[i]);
}

/**
 * The browser's subscription made against the server's current key: reused when it matches, made
 * again when the server's key changed (its data-protection keys were reset), created when missing.
 */
async function ensureSubscription(publicKey: string): Promise<PushSubscription | null> {
  const reg = await registration();
  if (!reg) return null;
  const key = urlBase64ToBytes(publicKey);
  const existing = await reg.pushManager.getSubscription();
  if (existing && sameKey(existing.options.applicationServerKey, key)) return existing;
  if (existing) await existing.unsubscribe().catch(() => false);
  return reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key });
}

const webPush: PushChannel = {
  async state(wanted) {
    if (!pushSupported()) return isIosDevice() && !isInstalledApp() ? 'install' : 'unsupported';
    if (Notification.permission === 'denied') return 'denied';
    if (!wanted || Notification.permission !== 'granted') return 'off';
    const reg = await registration();
    const subscription = await reg?.pushManager.getSubscription();
    return subscription ? 'on' : 'off';
  },

  async enable(userId) {
    if (!pushSupported()) return webPush.state(false);
    // First, while the tap still counts: iOS only shows the prompt inside a user gesture.
    const permission =
      Notification.permission === 'default'
        ? await Notification.requestPermission()
        : Notification.permission;
    if (permission === 'denied') return 'denied';
    if (permission !== 'granted') return 'off';

    const config = await fetchPushConfig();
    if (!config.enabled || !config.publicKey) return 'unavailable';
    const subscription = await ensureSubscription(config.publicKey);
    if (!subscription) return 'unsupported';
    await savePushSubscription(subscription.toJSON(), userId);
    return 'on';
  },

  // Browsers rotate subscriptions, the server drops dead ones, and its key may have changed.
  async sync(userId) {
    if (!pushSupported() || Notification.permission !== 'granted') return;
    const config = await fetchPushConfig();
    if (!config.enabled || !config.publicKey) return;
    const subscription = await ensureSubscription(config.publicKey);
    if (subscription) await savePushSubscription(subscription.toJSON(), userId);
  },

  // The browser's subscription itself stays: another account in this browser may still use it.
  async forget() {
    if (!pushSupported()) return;
    const reg = await registration();
    const subscription = await reg?.pushManager.getSubscription();
    if (subscription) await removePushSubscription(subscription.endpoint);
  },

  setBadge(count) {
    const nav = navigator as Navigator & {
      setAppBadge?: (n?: number) => Promise<void>;
      clearAppBadge?: () => Promise<void>;
    };
    try {
      if (count > 0) void nav.setAppBadge?.(count).catch(() => {});
      else void nav.clearAppBadge?.().catch(() => {});
    } catch {
      // Not supported here.
    }
  }
};

/** The one place that knows there are two ways to be notified. */
function channel(): PushChannel {
  return nativePushChannel() ?? webPush;
}

/** Where this device and this account stand. */
export async function pushState(userId: string | null | undefined): Promise<PushState> {
  return channel().state(!!userId && pref(userId) === 'on');
}

/** Where this device and this account stand, along with server-reported app alert eligibility. */
export async function pushStatus(userId: string | null | undefined): Promise<PushStatus> {
  const active = channel();
  const wanted = !!userId && pref(userId) === 'on';
  if (active.status) return active.status(wanted);
  return { state: await active.state(wanted), appAlertCategories: null };
}

/** Turn notifications on for this account on this device. Call it from a tap. */
export async function enablePush(userId: string): Promise<PushState> {
  const state = await channel().enable(userId);
  if (state === 'on') {
    setPref(userId, 'on');
    clearPushAskDismissed(userId);
  }
  return state;
}

/** Stop notifying this account here: the server forgets this device for it. */
export async function disablePush(userId: string): Promise<void> {
  await channel().forget();
  setPref(userId, 'off');
}

/**
 * On app start: when this account has notifications on here, make sure the server still holds this
 * device's current registration. Quiet — never prompts.
 */
export async function syncPush(userId: string | null | undefined): Promise<void> {
  if (!userId || pref(userId) !== 'on') return;
  try {
    await channel().sync(userId);
  } catch {
    // Next start tries again.
  }
}

/** Signing out of this device: this account's notifications must stop arriving here. */
export async function forgetPushOnSignOut(): Promise<void> {
  try {
    await channel().forget();
  } catch {
    // Signing out goes ahead: revoking every session also drops the account's registrations.
  }
}

/** Put the unread count on the app's icon (where the device supports it). */
export function setAppBadge(count: number): void {
  channel().setBadge(count);
}

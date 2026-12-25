import { requestJson, requestVoid } from '#lib/api/core.ts';

export type AppAlertCategory = 'releases' | 'admin';

export interface PushConfig {
  enabled: boolean;
  publicKey?: string | null;
  /** The iPhone app the server can notify (by bundle id), or null when it can notify none. */
  apns?: { bundleId: string } | null;
  /** Alert categories this account can receive in the iOS app. Optional for older servers. */
  appAlertCategories?: AppAlertCategory[] | null;
}

export async function fetchPushConfig(): Promise<PushConfig> {
  return requestJson<PushConfig>('/api/push/config');
}

/** Saves this browser's subscription (the shape of `PushSubscription.toJSON()`) for `userId`, which must still be the one signed in. */
export async function savePushSubscription(
  subscription: PushSubscriptionJSON,
  userId: string
): Promise<void> {
  return requestVoid(
    '/api/push/subscriptions',
    {
      method: 'POST',
      body: JSON.stringify({ ...subscription, userId })
    },
    'Could not turn on notifications. Try again in a moment.'
  );
}

/** Throws when the server did not forget it, so "off" is never shown for a device still notified. */
export async function removePushSubscription(endpoint: string): Promise<void> {
  return requestVoid(
    '/api/push/unsubscribe',
    {
      method: 'POST',
      body: JSON.stringify({ endpoint }),
      keepalive: true
    },
    'Could not turn off notifications. Try again in a moment.'
  );
}

/** What the iPhone app's `Push` plugin got from Apple's push service when it registered. */
export interface PushDevice {
  token: string;
  environment: 'production' | 'development';
  bundleId: string;
  /** The account it is meant for; the server refuses it when another one is signed in by then. */
  userId: string;
}

/** Saves the iPhone app's device token for the signed-in account. */
export async function savePushDevice(device: PushDevice): Promise<void> {
  return requestVoid(
    '/api/push/devices',
    {
      method: 'POST',
      body: JSON.stringify(device)
    },
    'Could not turn on notifications. Try again in a moment.'
  );
}

/** Throws when the server did not forget it, as {@link removePushSubscription} does. */
export async function removePushDevice(token: string): Promise<void> {
  return requestVoid(
    '/api/push/devices/remove',
    {
      method: 'POST',
      body: JSON.stringify({ token }),
      keepalive: true
    },
    'Could not turn off notifications. Try again in a moment.'
  );
}

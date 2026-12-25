/**
 * The way notifications reach this device. There are two, and a device has exactly one: Web Push
 * in a browser or the installed web app (`web-push.ts`), and Apple's push service in the iPhone
 * app (`native/push.ts`), whose web view has no Web Push. `web-push.ts` picks one and everything
 * else goes through its functions, so no caller asks which it is.
 */

import type { AppAlertCategory } from '#lib/api/push.ts';

export type PushState =
  /** This browser cannot receive push at all. */
  | 'unsupported'
  /** An iPhone/iPad in a Safari tab: it can, once the app is added to the Home Screen. */
  | 'install'
  /** The server has notifications switched off, or cannot notify this app. */
  | 'unavailable'
  /** The person blocked notifications; only the browser's or the phone's settings can undo it. */
  | 'denied'
  | 'off'
  | 'on';

export interface PushStatus {
  state: PushState;
  /**
   * Alert categories the server reports this account can receive in the native iOS app, or `null`
   * when the channel does not filter by app categories (Web Push) or an older server omitted them.
   */
  appAlertCategories: AppAlertCategory[] | null;
}

export interface PushChannel {
  /**
   * Where this device stands. `wanted` is whether the signed-in account turned notifications on
   * here: without it the answer is never `'on'`.
   */
  state(wanted: boolean): Promise<PushState>;
  /** Where this device stands alongside server-reported app alert eligibility when available. */
  status?(wanted: boolean): Promise<PushStatus>;
  /**
   * Ask for permission if needed, register this device and save it for `userId`. The server
   * refuses the save when another account is signed in by the time it arrives (an account switch
   * while the device was registering): that one never asked to be notified here.
   */
  enable(userId: string): Promise<PushState>;
  /** Save this device's current registration again, for `userId` as `enable` does. Never prompts. */
  sync(userId: string): Promise<void>;
  /** Make the server forget this device for the signed-in account. */
  forget(): Promise<void>;
  setBadge(count: number): void;
}

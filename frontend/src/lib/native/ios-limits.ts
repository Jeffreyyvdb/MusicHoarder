import { nativePlatform } from '#lib/native/shell.ts';

/**
 * What the iOS app leaves out, because the App Store does not allow it there. The pages ask here;
 * nothing else decides it.
 *
 * It depends on the platform and on nothing else. Never on the account, the demo, a reviewer or a
 * date: an app that shows App Review something other than what its users get can be removed from the
 * store. Browsers (the installed web app included) and the Android app keep everything.
 *
 * These are display decisions, like `#lib/auth/capabilities`: the server still does what it does for
 * the same account in a browser.
 *
 * The answer comes from the bridge the app injects, which only the page can see. On the server
 * everything is offered, and the (app) layout's universal load applies the real answer before
 * anything renders.
 */

/**
 * Whether this app offers ways to get music or videos from other services: requests and the wishlist,
 * adding from a link, the catalog and discographies, following artists, Soulseek, a music video
 * search, and the settings behind them. App Review guideline 5.2.3 forbids saving media from
 * third-party sources without their permission.
 *
 * Playing the library, and keeping copies of its songs on the phone, is not this.
 */
export function offersMusicSources(): boolean {
  return nativePlatform() !== 'ios';
}

/**
 * Whether this app offers Chats: the pages, sending a song to someone, and the unread badges. App
 * Review guideline 1.2 asks an app where people send each other content for a filter, a way to
 * report it and a way to block someone, and Chats has none of the three.
 */
export function offersChats(): boolean {
  return nativePlatform() !== 'ios';
}

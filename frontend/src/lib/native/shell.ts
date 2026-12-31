/**
 * The native shell (`mobile/` at the repo root, built for iOS and Android): the same pages, loaded
 * from this server into a Capacitor web view, with a native audio player behind the transport.
 *
 * Capacitor injects `window.Capacitor` into every page the shell loads, so nothing is imported
 * here and a browser pays nothing for it. Only the two entry points the injected bridge always has
 * are used (`nativePromise`, `addListener`), which keeps this free of a version-matched
 * `@capacitor/core` in the web bundle.
 */

interface CapacitorBridge {
  isNativePlatform?: () => boolean;
  getPlatform?: () => string;
  PluginHeaders?: { name: string; methods?: { name: string }[] }[];
  nativePromise?: (plugin: string, method: string, options?: unknown) => Promise<unknown>;
  addListener?: (plugin: string, event: string, callback: (data: unknown) => void) => unknown;
}

function bridge(): CapacitorBridge | null {
  if (typeof window === 'undefined') return null;
  const cap = (window as Window & { Capacitor?: CapacitorBridge }).Capacitor;
  return cap?.isNativePlatform?.() === true ? cap : null;
}

/** True when the page runs inside the native shell rather than a browser or a Home Screen app. */
export function isNativeShell(): boolean {
  return bridge() !== null;
}

export type NativePlatform = 'ios' | 'android';

/** Which system the shell runs on, or null outside it. */
export function nativePlatform(): NativePlatform | null {
  const platform = bridge()?.getPlatform?.();
  return platform === 'ios' || platform === 'android' ? platform : null;
}

/** One native plugin, as the calls and events it takes. */
export interface NativePlugin {
  call(method: string, options?: Record<string, unknown>): Promise<unknown>;
  listen(event: string, handler: (data: unknown) => void): void;
}

/**
 * Whether the app can be pointed at another server (the `ShellServer` plugin, `mobile/plugin`):
 * the app asks for its server on first start, and this lets the user go back to that question.
 */
export function canChangeServer(): boolean {
  return nativePlugin('ShellServer') !== null;
}

/**
 * Whether this build's `ShellServer` plugin supports `setServer`, which verifies a new server
 * before switching to it instead of clearing the saved server first.
 */
export function canSetServer(): boolean {
  return hasMethod('ShellServer', 'setServer');
}

/**
 * Verify and switch to `url` through `ShellServer.setServer`. On success the app rebuilds its web
 * view for the new server; on failure the native rejection (`invalid`, `unreachable`,
 * `not_musichoarder`, `local_network`) propagates unchanged while playback and widgets stay intact.
 */
export async function setServer(url: string): Promise<void> {
  await nativePlugin('ShellServer')?.call('setServer', { url });
}

/**
 * Forget the server this app loads and show its bundled page, which asks for another. The app
 * rebuilds its web view, so nothing after this call runs; the account stays signed in on the
 * server it leaves, for when the user comes back to it.
 */
export async function changeServer(): Promise<void> {
  await nativePlugin('ShellServer')?.call('clearServer');
}

/** The shell's plugin of that name, or null outside the shell or in a build without it. */
export function nativePlugin(name: string): NativePlugin | null {
  const cap = bridge();
  const { nativePromise, addListener } = cap ?? {};
  if (!cap || !nativePromise || !addListener) return null;
  if (!cap.PluginHeaders?.some((header) => header.name === name)) return null;
  return {
    call: (method, options) => nativePromise(name, method, options ?? {}),
    listen: (event, handler) => void addListener(name, event, handler)
  };
}

/**
 * Whether this build's plugin has `method`. Capacitor leaves a call to a method the build lacks
 * pending forever, on both systems, so a method added after a plugin first shipped is only ever
 * called behind this.
 */
export function hasMethod(plugin: string, method: string): boolean {
  const header = bridge()?.PluginHeaders?.find((entry) => entry.name === plugin);
  return header?.methods?.some((entry) => entry.name === method) === true;
}

/**
 * The pathname of an in-app path the app handed back (a widget's tile, a tapped notification), or
 * null when it is anything but a same-origin absolute path: `/x`, never `//host`, a scheme or a
 * control character. What the app holds originated outside the page, so nothing else is followed.
 */
export function appPathname(path: string): string | null {
  // eslint-disable-next-line no-control-regex -- control characters in a path are refused on purpose
  if (!/^\/(?![/\\])/.test(path) || /[\u0000-\u001f]/.test(path)) return null;
  try {
    const url = new URL(path, 'http://app.invalid');
    return url.origin === 'http://app.invalid' ? url.pathname : null;
  } catch {
    return null;
  }
}

/**
 * Read a plugin's tap mailbox (a tapped widget or notification): at once, when the page becomes
 * visible and on the app's `event` nudge. The native read is destructive, so the three triggers
 * cannot answer one tap twice. Returns a stop function.
 */
export function onTapMailbox(
  plugin: NativePlugin,
  method: string,
  event: string,
  onAnswer: (answer: unknown) => void
): () => void {
  let stopped = false;
  // The bridge offers no way to take a listener off, so a stopped one must not read the mailbox:
  // the read is destructive, and the live subscription would lose the tap.
  const pull = () => {
    if (stopped) return;
    plugin.call(method).then(
      (answer) => {
        if (!stopped) onAnswer(answer);
      },
      () => {}
    );
  };
  const onVisible = () => {
    if (document.visibilityState === 'visible') pull();
  };
  plugin.listen(event, pull);
  document.addEventListener('visibilitychange', onVisible);
  pull();
  return () => {
    stopped = true;
    document.removeEventListener('visibilitychange', onVisible);
  };
}

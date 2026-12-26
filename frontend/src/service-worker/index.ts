import { version } from '$app/env';
import { asset } from '$app/paths';
import { self } from '$app/service-worker';
import { API_PREFIX, LIBRARY_ALBUMS_PATH, LIBRARY_SONGS_PATH } from '#lib/library-requests.ts';

/**
 * Deliberately minimal service worker.
 *
 * What it does: precaches one static page and serves it when a *top-level navigation* fails at
 * the network level, so an installed (home-screen) app launched without connectivity shows a
 * MusicHoarder "you're offline" screen instead of the browser's error page. SvelteKit registers
 * it automatically because this file exists (`serviceWorker.register` defaults to true).
 *
 * It also shows chat notifications (Web Push): a `push` becomes a notification, and tapping one
 * brings the app forward on the conversation. Neither touches a cache or a fetch.
 *
 * What it deliberately does NOT do: cache HTML, API responses, audio, or the build's JS/CSS.
 * The app is a thin client over its own API (nothing works offline anyway), `/_app/immutable/*`
 * already ships with `Cache-Control: immutable` so the HTTP cache covers it, and SvelteKit's
 * version check assumes HTML always comes from the server. A caching layer
 * here would turn every deploy into a stale-shell bug — keep it this small.
 */
const sw = self;

const CACHE = `mh-offline-${version}`;
const OFFLINE_URL = asset('offline.html');
/** Without the query: the album list is asked for in two variants. */
const LIBRARY_LISTS = [LIBRARY_SONGS_PATH, LIBRARY_ALBUMS_PATH].map(
  (path) => (API_PREFIX + path).split('?')[0]
);

function isLibraryList(url: string): boolean {
  const { origin, pathname } = new URL(url);
  return origin === sw.location.origin && LIBRARY_LISTS.includes(pathname);
}

sw.addEventListener('install', (event) => {
  event.waitUntil(
    caches
      .open(CACHE)
      // `reload` bypasses the HTTP cache so a redeploy always picks up the current page.
      .then((cache) => cache.add(new Request(OFFLINE_URL, { cache: 'reload' })))
      // Nothing else is cached, so taking over open tabs immediately is safe.
      .then(() => sw.skipWaiting())
  );
});

sw.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) =>
        Promise.all(keys.filter((key) => key !== CACHE).map((key) => caches.delete(key)))
      )
      .then(() => sw.clients.claim())
  );
});

sw.addEventListener('fetch', (event) => {
  if (event.request.method !== 'GET') return;

  // Checked before `no-cache`, because reloading a page is a navigation with that cache mode.
  if (event.request.mode === 'navigate') {
    event.respondWith(
      fetch(event.request).catch(async (err: unknown) => {
        // Only a *network* failure lands here; a server response (5xx included) went through above,
        // so the app's own error page keeps handling those.
        const offline = await caches.match(OFFLINE_URL);
        if (offline) return offline;
        throw err;
      })
    );
    return;
  }

  // WebKit never looks in its HTTP cache for a request a worker leaves alone. A `no-cache` request
  // for a library list (on an app open) asks for exactly that, so the worker sends it itself.
  // Everything else — other API calls, SSE streams, audio range requests, build chunks, the
  // `_app/version.json` poll — never passes through this worker.
  if (event.request.cache === 'no-cache' && isLibraryList(event.request.url)) {
    event.respondWith(fetch(event.request));
  }
});

// ── Notifications ──────────────────────────────────────────────────────────────────────────────

/** What the API sends (`WebPushPayload` in Notifications/PushDispatcher.cs). */
type PushPayload = {
  type?: string;
  userId?: string;
  conversationId?: string;
  title?: string;
  body?: string;
  url?: string;
  tag?: string;
  /** The account's unread total, for the app icon. */
  badge?: number;
};

type BadgeNavigator = WorkerNavigator & { setAppBadge?: (n?: number) => Promise<void> };

/** Same-origin paths only: a notification can never send the app somewhere else. */
function targetUrl(payload: PushPayload): string {
  const path =
    typeof payload.url === 'string' && payload.url.startsWith('/') && !payload.url.startsWith('//')
      ? payload.url
      : '/chats';
  const url = new URL(path, sw.location.origin);
  // A browser can hold several accounts; the page switches if this one is not the active one.
  if (payload.userId) url.searchParams.set('account', payload.userId);
  return url.pathname + url.search;
}

sw.addEventListener('push', (event) => {
  let payload: PushPayload = {};
  try {
    payload = (event.data?.json() ?? {}) as PushPayload;
  } catch {
    payload = { body: event.data?.text() };
  }

  const title = payload.title || 'MusicHoarder';
  const options: NotificationOptions & { renotify?: boolean } = {
    body: payload.body || 'New message',
    icon: asset('icon-192.png'),
    badge: asset('icon-maskable-192.png'),
    // One notification per conversation: a newer message replaces the older one — and still buzzes.
    tag: payload.tag || 'chat',
    renotify: true,
    data: { url: targetUrl(payload) }
  };

  const badge = typeof payload.badge === 'number' ? payload.badge : null;
  const nav = sw.navigator as BadgeNavigator;
  event.waitUntil(
    Promise.all([
      // Every push must show a notification (Safari revokes a subscription that stays silent).
      sw.registration.showNotification(title, options),
      badge != null && nav.setAppBadge ? nav.setAppBadge(badge).catch(() => {}) : Promise.resolve()
    ])
  );
});

sw.addEventListener('notificationclick', (event) => {
  event.notification.close();
  const url = (event.notification.data as { url?: string } | null)?.url ?? '/chats';

  event.waitUntil(
    (async () => {
      const windows = await sw.clients.matchAll({ type: 'window', includeUncontrolled: true });
      const open = windows.find((c) => new URL(c.url).origin === sw.location.origin);
      if (open) {
        // Ask the page to navigate itself (a client-side goto), so music playing in it keeps playing
        // — `WindowClient.navigate` would reload the whole app.
        open.postMessage({ type: 'mh:navigate', url });
        await open.focus().catch(() => undefined);
        return;
      }
      await sw.clients.openWindow(url);
    })()
  );
});

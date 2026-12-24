import { version } from '$app/env';
import {
  PUBLIC_ANALYTICS_ENABLED,
  PUBLIC_UMAMI_RECORDER_SRC,
  PUBLIC_UMAMI_SRC,
  PUBLIC_UMAMI_WEBSITE_ID
} from '$app/env/public';
import { analyticsConfigured } from './config.ts';
import type { EventName } from './events.ts';
import { pageKey, pageUrl, referrerUrl } from './page-path.ts';

/**
 * The client side of the self-hosted Umami analytics: loads the tracker, cleans what it sends, and
 * is the only way the app reports an event.
 *
 * Two switches turn all of it off. For the whole instance, `PUBLIC_ANALYTICS_ENABLED=false` (or no
 * Umami address at all): no script, no request, no listener. For one browser,
 * {@link setTrackingAllowed}, which Settings and the privacy page offer.
 *
 * The tracker is added from here rather than written into the page: on a server-rendered page a
 * tag in the HTML could run before `beforeSend` exists, and send a share link's token.
 *
 * Silent in every failure mode: blocked, unreachable, slow. Analytics is never something a page
 * waits on.
 */

export type EventData = Record<string, string | number | boolean>;

type Payload = { url?: string; referrer?: string; title?: string; name?: string } & Record<
  string,
  unknown
>;

type Tracker = {
  track: (event: string, data?: EventData) => unknown;
  identify: (data: EventData) => unknown;
};

type AnalyticsWindow = Window & {
  umami?: Tracker;
  mhBeforeSend?: (type: string, payload: Payload) => Payload | null;
};

/** Umami's own opt-out key: its tracker checks it before every request, and so do we. */
export const OPT_OUT_KEY = 'umami.disabled';

/** Events kept while the tracker loads; past this it is not coming. */
const MAX_WAITING = 100;

let phase: 'idle' | 'loading' | 'ready' | 'failed' = 'idle';
let waiting: ((tracker: Tracker) => void)[] = [];
let allowedHere = true;
let started = false;
let recorderWanted = false;
let recorderLoaded = false;
let surface = 'browser';
let lastPage: string | null = null;
/** The tracker, taken off `window` while this browser is opted out. */
let parked: Tracker | undefined;

const win = () => window as AnalyticsWindow;

export function analyticsAvailable(): boolean {
  return analyticsConfigured({
    enabled: PUBLIC_ANALYTICS_ENABLED,
    src: PUBLIC_UMAMI_SRC,
    websiteId: PUBLIC_UMAMI_WEBSITE_ID
  });
}

/** Whether this browser lets itself be counted. */
export function trackingAllowed(): boolean {
  if (typeof window === 'undefined') return true;
  try {
    return allowedHere && !window.localStorage.getItem(OPT_OUT_KEY);
  } catch {
    return allowedHere;
  }
}

/** Every request the tracker makes passes here first. */
function beforeSend(type: string, payload: Payload): Payload | null {
  if (!payload) return null;
  const url = payload.url ?? '';
  if (type === 'event' && !payload.name) {
    const page = pageKey(url);
    if (page === lastPage) return null;
    lastPage = page;
  }
  const clean = { ...payload, url: pageUrl(url) };
  if (payload.referrer) clean.referrer = referrerUrl(payload.referrer, window.location.origin);
  // The tab's title names the album or person on the page.
  delete clean.title;
  return clean;
}

function addScript(src: string, data: Record<string, string>, onDone?: (ok: boolean) => void) {
  const script = document.createElement('script');
  script.src = src;
  script.async = false; // in the order they are added: the recorder needs the tracker
  Object.assign(script.dataset, { websiteId: PUBLIC_UMAMI_WEBSITE_ID, ...data });
  script.onload = () => onDone?.(true);
  script.onerror = () => onDone?.(false);
  document.head.append(script);
}

function load(): void {
  if (!started || !analyticsAvailable() || !trackingAllowed()) return;
  if (phase === 'idle') {
    phase = 'loading';
    win().mhBeforeSend = beforeSend;
    addScript(
      PUBLIC_UMAMI_SRC!,
      {
        beforeSend: 'mhBeforeSend',
        performance: 'true',
        // Umami 3.5 and later; an older server's tracker ignores these two. Not in the app shells,
        // whose store listings declare no crash logs (mobile/store/README.md).
        errors: String(!surface.endsWith('-app')),
        release: version,
        // Every report in Umami can be filtered by tag: the browser, the installed app, the shells.
        tag: surface
      },
      (ok) => {
        phase = ok && win().umami ? 'ready' : 'failed';
        // Opted out while it loaded: off again before anything is sent.
        if (!trackingAllowed()) return park();
        const tracker = win().umami;
        const events = waiting;
        waiting = [];
        if (tracker) for (const run of events) run(tracker);
      }
    );
  }
  if (recorderWanted && !recorderLoaded && PUBLIC_UMAMI_RECORDER_SRC) {
    recorderLoaded = true;
    // Umami 3.2 and later take these from the website's settings instead of the tag.
    addScript(PUBLIC_UMAMI_RECORDER_SRC, {
      sampleRate: '1',
      maskLevel: 'moderate',
      maxDuration: '300000'
    });
  }
}

/** The recorder asks `window.umami` for its session before it sends; without one it sends nothing. */
function park(): void {
  waiting = [];
  if (!win().umami) return;
  parked = win().umami;
  delete win().umami;
}

/** Starts the tracker, once, in a browser that allows it. `where` tells the app shells apart. */
export function startAnalytics(where: string): void {
  started = true;
  surface = where;
  load();
}

/** Adds the session recorder; the caller decides on which pages. */
export function startRecorder(): void {
  recorderWanted = true;
  load();
}

/** The switch for this browser. Takes effect at once, both ways, without a reload. */
export function setTrackingAllowed(allowed: boolean): void {
  allowedHere = allowed;
  try {
    if (allowed) window.localStorage.removeItem(OPT_OUT_KEY);
    else window.localStorage.setItem(OPT_OUT_KEY, '1');
  } catch {
    // Storage is blocked: the choice holds until the page closes.
  }
  applyChoice();
}

/** Follows the stored choice, also when another tab changed it. */
export function applyChoice(): void {
  if (!trackingAllowed()) return park();
  if (parked) {
    win().umami = parked;
    parked = undefined;
  }
  load();
}

function send(run: (tracker: Tracker) => unknown): void {
  if (typeof window === 'undefined' || !analyticsAvailable() || !trackingAllowed()) return;
  const guarded = (tracker: Tracker) => {
    try {
      void Promise.resolve(run(tracker)).catch(() => {});
    } catch {
      // The tracker threw; nothing to do about it.
    }
  };
  const tracker = win().umami;
  if (phase === 'ready' && tracker) guarded(tracker);
  else if (phase !== 'failed' && phase !== 'ready' && waiting.length < MAX_WAITING) {
    waiting.push(guarded);
  }
}

/** Reports a named event. Every name is in `events.ts`. */
export function trackEvent(name: EventName, data?: EventData): void {
  send((tracker) => tracker.track(name, data));
}

/** Reports a pressed control by the name the build gave it (`clicks.ts`). */
export function trackControl(name: string, data?: EventData): void {
  send((tracker) => tracker.track(name, data));
}

/** Says what kind of visitor this session is, never who. */
export function describeSession(data: EventData): void {
  send((tracker) => tracker.identify(data));
}

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const env = vi.hoisted(() => ({}) as Record<string, string | undefined>);
vi.mock('$app/env', () => ({ version: '1.2.3' }));
// Getters, so a test can change a variable after umami.ts has imported it.
vi.mock('$app/env/public', () => ({
  get PUBLIC_ANALYTICS_ENABLED() {
    return env.PUBLIC_ANALYTICS_ENABLED;
  },
  get PUBLIC_UMAMI_SRC() {
    return env.PUBLIC_UMAMI_SRC;
  },
  get PUBLIC_UMAMI_WEBSITE_ID() {
    return env.PUBLIC_UMAMI_WEBSITE_ID;
  },
  get PUBLIC_UMAMI_RECORDER_SRC() {
    return env.PUBLIC_UMAMI_RECORDER_SRC;
  }
}));

type Script = { src: string; dataset: Record<string, string>; onload: () => void };
type Payload = Record<string, unknown>;

/** A page: its scripts, its storage, and a tracker that appears when the script "loads". */
function stubPage() {
  const scripts: Script[] = [];
  const stored = new Map<string, string>();
  const tracker = { track: vi.fn(), identify: vi.fn() };
  const win = {
    location: { origin: 'https://m.example' },
    localStorage: {
      getItem: (key: string) => stored.get(key) ?? null,
      setItem: (key: string, value: string) => void stored.set(key, value),
      removeItem: (key: string) => void stored.delete(key)
    },
    umami: undefined as typeof tracker | undefined,
    mhBeforeSend: undefined as ((type: string, payload: Payload) => Payload | null) | undefined
  };
  const nav = {
    globalPrivacyControl: undefined as boolean | undefined,
    doNotTrack: null as string | null
  };
  vi.stubGlobal('window', win);
  vi.stubGlobal('navigator', nav);
  vi.stubGlobal('document', {
    createElement: () => ({ dataset: {} }),
    head: { append: (script: Script) => scripts.push(script) }
  });
  const loadTracker = () => {
    win.umami = tracker;
    scripts[0].onload();
  };
  return { win, nav, scripts, stored, tracker, loadTracker };
}

describe('usage analytics', () => {
  let page: ReturnType<typeof stubPage>;
  let umami: typeof import('./umami.ts');

  beforeEach(async () => {
    vi.resetModules();
    page = stubPage();
    env.PUBLIC_ANALYTICS_ENABLED = undefined;
    env.PUBLIC_UMAMI_SRC = 'https://umami.example/script.js';
    env.PUBLIC_UMAMI_WEBSITE_ID = 'site';
    env.PUBLIC_UMAMI_RECORDER_SRC = 'https://umami.example/recorder.js';
    umami = await import('./umami.ts');
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('sends what happened while the tracker was loading, once it is there', () => {
    umami.trackEvent('share-open', { scope: 'song' });
    umami.startAnalytics('browser');
    umami.trackEvent('playlist-create');
    expect(page.tracker.track).not.toHaveBeenCalled();
    page.loadTracker();
    expect(page.tracker.track.mock.calls).toEqual([
      ['share-open', { scope: 'song' }],
      ['playlist-create', undefined]
    ]);
  });

  it.each(['false', '0', 'off', ' FALSE '])(
    'loads and sends nothing with the switch at %j',
    (value) => {
      env.PUBLIC_ANALYTICS_ENABLED = value;
      umami.startAnalytics('browser');
      umami.startRecorder();
      umami.trackEvent('share-open');
      umami.setTrackingAllowed(true);
      expect(umami.analyticsAvailable()).toBe(false);
      expect(page.scripts).toEqual([]);
    }
  );

  it('loads nothing without an Umami address', () => {
    env.PUBLIC_UMAMI_SRC = '';
    umami.startAnalytics('browser');
    expect(page.scripts).toEqual([]);
  });

  it('loads nothing in a browser that opted out, until it opts in', () => {
    page.stored.set('umami.disabled', '1');
    umami.startAnalytics('browser');
    umami.startRecorder();
    umami.trackEvent('share-open');
    expect(page.scripts).toEqual([]);
    umami.setTrackingAllowed(true);
    expect(page.scripts.map((s) => s.src)).toEqual([
      'https://umami.example/script.js',
      'https://umami.example/recorder.js'
    ]);
  });

  it('stops at once when switched off, recorder included, and resumes when switched on', () => {
    umami.startAnalytics('browser');
    page.loadTracker();
    umami.setTrackingAllowed(false);
    umami.trackEvent('share-open');
    expect(page.tracker.track).not.toHaveBeenCalled();
    expect(page.stored.get('umami.disabled')).toBe('1');
    // The recorder reads its session off window.umami, and sends nothing without one.
    expect(page.win.umami).toBeUndefined();

    umami.setTrackingAllowed(true);
    umami.trackEvent('share-open');
    expect(page.tracker.track).toHaveBeenCalledOnce();
  });

  it('stays off when switched off while the tracker loads', () => {
    umami.startAnalytics('browser');
    umami.trackEvent('share-open');
    umami.setTrackingAllowed(false);
    page.loadTracker();
    expect(page.win.umami).toBeUndefined();
    expect(page.tracker.track).not.toHaveBeenCalled();
  });

  it('swallows a tracker that throws or rejects', () => {
    umami.startAnalytics('browser');
    page.loadTracker();
    page.tracker.track.mockImplementationOnce(() => {
      throw new Error('nope');
    });
    expect(() => umami.trackEvent('share-open')).not.toThrow();
    page.tracker.track.mockRejectedValueOnce(new Error('nope'));
    expect(() => umami.trackEvent('share-open')).not.toThrow();
  });

  it('never lets a token, a title or a search out', () => {
    umami.startAnalytics('browser');
    const sent = page.win.mhBeforeSend!('event', {
      website: 'site',
      url: 'https://m.example/share/s3cr3t?q=private',
      referrer: 'https://m.example/invite/s3cr3t',
      title: 'Night Drive · MusicHoarder'
    });
    expect(sent).toEqual({ website: 'site', url: '/share/:token', referrer: '/invite/:token' });
  });

  it('counts a page once while a search rewrites its URL, and again on the way back', () => {
    umami.startAnalytics('browser');
    const view = (url: string) => page.win.mhBeforeSend!('event', { url }) !== null;
    expect(view('/tracks')).toBe(true);
    expect(view('/tracks?q=a')).toBe(false);
    expect(
      page.win.mhBeforeSend!('event', { url: '/tracks?q=a', name: 'song-like' })
    ).not.toBeNull();
    expect(view('/overview')).toBe(true);
    expect(view('/tracks')).toBe(true);
  });

  it.each([
    ['browser', 'true'],
    ['ios-app', 'false']
  ] as const)('collects page errors on the web, not in the app shells (%s)', (shell, errors) => {
    umami.startAnalytics(shell);
    expect(page.scripts[0].dataset).toMatchObject({ errors, tag: shell });
  });

  it('classifies secret-URL routes as non-recordable and normal app routes as recordable', () => {
    for (const path of [
      '/share/secret-token',
      '/share',
      '/share-target',
      '/invite/secret-token',
      '/invite',
      '/auth/app',
      '/login'
    ]) {
      expect(umami.isRecordablePath(path)).toBe(false);
    }
    for (const path of ['/library', '/overview', '/shares', '/settings', '/privacy']) {
      expect(umami.isRecordablePath(path)).toBe(true);
    }
  });

  it('suspends the recorder on a secret route, removing window.umami for the rest of the tab session', () => {
    umami.startAnalytics('browser');
    umami.startRecorder();
    page.loadTracker();
    expect(page.win.umami).toBe(page.tracker);

    umami.suspendRecorder();
    expect(page.win.umami).toBeUndefined();

    // Returning to a recordable route or toggling opt-in does not unpark the buffered recorder.
    umami.startRecorder();
    umami.setTrackingAllowed(true);
    umami.trackEvent('share-open');
    expect(page.win.umami).toBeUndefined();
    expect(page.tracker.track).not.toHaveBeenCalled();
  });

  it('keeps window.umami parked if suspended while the tracker script is still loading', () => {
    umami.startAnalytics('browser');
    umami.startRecorder();
    umami.trackEvent('share-open');
    umami.suspendRecorder();
    page.loadTracker();
    expect(page.win.umami).toBeUndefined();
    expect(page.tracker.track).not.toHaveBeenCalled();
  });

  it('goes on counting after a secret route when no recorder was loaded', () => {
    umami.startAnalytics('browser');
    page.loadTracker();
    umami.suspendRecorder();
    umami.trackEvent('share-open');
    expect(page.tracker.track).toHaveBeenCalledTimes(1);
  });

  it('honors Global Privacy Control by default and loads nothing until explicit opt-in', () => {
    page.nav.globalPrivacyControl = true;
    expect(umami.trackingAllowed()).toBe(false);

    umami.startAnalytics('browser');
    umami.startRecorder();
    umami.trackEvent('share-open');
    expect(page.scripts).toEqual([]);

    umami.setTrackingAllowed(true);
    expect(umami.trackingAllowed()).toBe(true);
    expect(page.stored.get(umami.OPT_IN_KEY)).toBe('1');
    expect(page.scripts.map((s) => s.src)).toEqual([
      'https://umami.example/script.js',
      'https://umami.example/recorder.js'
    ]);

    page.loadTracker();
    umami.setTrackingAllowed(false);
    expect(umami.trackingAllowed()).toBe(false);
    expect(page.stored.get(umami.OPT_OUT_KEY)).toBe('1');
    expect(page.stored.get(umami.OPT_IN_KEY)).toBeUndefined();
    expect(page.win.umami).toBeUndefined();
  });

  it('honors Do Not Track by default and allows explicit opt-in override', () => {
    page.nav.doNotTrack = '1';
    expect(umami.trackingAllowed()).toBe(false);

    umami.startAnalytics('browser');
    umami.startRecorder();
    expect(page.scripts).toEqual([]);

    umami.setTrackingAllowed(true);
    expect(umami.trackingAllowed()).toBe(true);
    expect(page.scripts.map((s) => s.src)).toEqual([
      'https://umami.example/script.js',
      'https://umami.example/recorder.js'
    ]);

    umami.setTrackingAllowed(false);
    expect(umami.trackingAllowed()).toBe(false);
  });

  it('fails closed when localStorage throws', () => {
    page.win.localStorage.getItem = () => {
      throw new Error('blocked');
    };
    expect(umami.trackingAllowed()).toBe(false);
    umami.startAnalytics('browser');
    umami.startRecorder();
    expect(page.scripts).toEqual([]);
  });
});

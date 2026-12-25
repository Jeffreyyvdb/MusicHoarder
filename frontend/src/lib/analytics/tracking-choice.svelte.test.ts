import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const env = vi.hoisted(() => ({}) as Record<string, string | undefined>);
vi.mock('$app/env', () => ({ version: '1.2.3' }));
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

describe('trackingChoice', () => {
  let stored: Map<string, string>;
  let nav: { globalPrivacyControl?: boolean; doNotTrack?: string | null };
  let storageListeners: ((e: { key: string | null }) => void)[];

  beforeEach(() => {
    vi.resetModules();
    stored = new Map();
    nav = {};
    storageListeners = [];
    env.PUBLIC_ANALYTICS_ENABLED = undefined;
    env.PUBLIC_UMAMI_SRC = 'https://umami.example/script.js';
    env.PUBLIC_UMAMI_WEBSITE_ID = 'site';
    env.PUBLIC_UMAMI_RECORDER_SRC = 'https://umami.example/recorder.js';

    vi.stubGlobal('window', {
      localStorage: {
        getItem: (key: string) => stored.get(key) ?? null,
        setItem: (key: string, value: string) => void stored.set(key, value),
        removeItem: (key: string) => void stored.delete(key)
      },
      addEventListener: (event: string, listener: (e: { key: string | null }) => void) => {
        if (event === 'storage') storageListeners.push(listener);
      }
    });
    vi.stubGlobal('navigator', nav);
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('starts off when GPC is active and updates when explicitly toggled', async () => {
    nav.globalPrivacyControl = true;
    const { trackingChoice } = await import('./tracking-choice.svelte.ts');
    expect(trackingChoice.allowed).toBe(false);

    trackingChoice.set(true);
    expect(trackingChoice.allowed).toBe(true);

    trackingChoice.set(false);
    expect(trackingChoice.allowed).toBe(false);
  });

  it('starts off when DNT is active and syncs cross-tab opt-in storage events', async () => {
    nav.doNotTrack = '1';
    const { OPT_IN_KEY } = await import('./umami.ts');
    const { trackingChoice } = await import('./tracking-choice.svelte.ts');
    expect(trackingChoice.allowed).toBe(false);

    stored.set(OPT_IN_KEY, '1');
    for (const listener of storageListeners) listener({ key: OPT_IN_KEY });
    expect(trackingChoice.allowed).toBe(true);

    stored.delete(OPT_IN_KEY);
    for (const listener of storageListeners) listener({ key: OPT_IN_KEY });
    expect(trackingChoice.allowed).toBe(false);
  });
});

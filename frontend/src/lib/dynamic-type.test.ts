import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  DYNAMIC_TYPE_CHANGE,
  dynamicTypeScale,
  installDynamicType,
  scaleForBodySize
} from './dynamic-type';

/**
 * The iOS text styles scale by --mh-dt, the ratio of the system body size to the default 17pt.
 * These pin the clamp (so an extreme Text Size cannot blow the fixed-height chrome apart), that it
 * does nothing off iOS or in a non-WebKit engine claiming to be iOS, and that a change made while
 * the app was in the background is picked up when it becomes visible again.
 */

const IPHONE_UA =
  'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148';

function stubIos({
  bodyPx,
  rootPx = 16,
  supportsFont = true
}: {
  bodyPx: number;
  rootPx?: number;
  supportsFont?: boolean;
}) {
  const setProperty = vi.fn();
  const removeProperty = vi.fn();
  // A style that drops the system font keyword unless the engine "supports" it, as a CSSOM does.
  let font = '';
  const style = {
    cssText: '',
    get font() {
      return font;
    },
    set font(v: string) {
      if (supportsFont) font = v;
    }
  };
  const probe = { setAttribute: vi.fn(), style, textContent: '', remove: vi.fn() };
  const doc = Object.assign(new EventTarget(), {
    visibilityState: 'visible',
    documentElement: { style: { setProperty, removeProperty } },
    body: { appendChild: vi.fn() },
    createElement: vi.fn(() => probe)
  });
  const win = new EventTarget();
  const dispatch = vi.spyOn(win, 'dispatchEvent');
  let size = bodyPx;
  let rootSize = rootPx;
  vi.stubGlobal('window', win);
  vi.stubGlobal('document', doc);
  vi.stubGlobal('navigator', { userAgent: IPHONE_UA, maxTouchPoints: 5 });
  vi.stubGlobal(
    'getComputedStyle',
    vi.fn((el: unknown) =>
      el === probe
        ? { fontSize: `${size}px` }
        : { fontSize: `${rootSize}px`, getPropertyValue: () => '' }
    )
  );
  vi.stubGlobal(
    'CustomEvent',
    class extends Event {
      detail: unknown;
      constructor(type: string, init?: { detail?: unknown }) {
        super(type);
        this.detail = init?.detail;
      }
    }
  );
  return {
    doc,
    setProperty,
    removeProperty,
    probe,
    dispatch,
    setSize: (px: number) => (size = px),
    setRootSize: (px: number) => (rootSize = px)
  };
}

afterEach(() => vi.unstubAllGlobals());

describe('scaleForBodySize', () => {
  it('is the ratio to the 17pt default body', () => {
    expect(scaleForBodySize(17)).toBe(1);
    expect(scaleForBodySize(19)).toBe(1.118);
  });

  it('clamps to the range the chrome can take', () => {
    expect(scaleForBodySize(12)).toBe(0.82);
    expect(scaleForBodySize(25.5)).toBe(1.5);
    expect(scaleForBodySize(34)).toBe(2);
    expect(scaleForBodySize(53)).toBe(2);
  });

  it('falls back to 1 for an unreadable size', () => {
    expect(scaleForBodySize(NaN)).toBe(1);
    expect(scaleForBodySize(0)).toBe(1);
  });

  it('normalizes against rootPx / 16 to avoid double-scaling when root rem scales', () => {
    expect(scaleForBodySize(25.5, 24)).toBe(1);
    expect(scaleForBodySize(34, 32)).toBe(1);
    expect(scaleForBodySize(53, 32)).toBe(1);
    expect(scaleForBodySize(34, 24)).toBe(1.333);
  });
});

describe('dynamicTypeScale', () => {
  it('reflects desktop and Android root rem scaling when --mh-dt is unset', () => {
    vi.stubGlobal('document', { documentElement: {} });
    vi.stubGlobal(
      'getComputedStyle',
      vi.fn(() => ({ fontSize: '32px', getPropertyValue: () => '' }))
    );
    expect(dynamicTypeScale()).toBe(2);

    vi.stubGlobal(
      'getComputedStyle',
      vi.fn(() => ({ fontSize: '24px', getPropertyValue: () => '' }))
    );
    expect(dynamicTypeScale()).toBe(1.5);

    vi.stubGlobal(
      'getComputedStyle',
      vi.fn(() => ({ fontSize: '16px', getPropertyValue: () => '' }))
    );
    expect(dynamicTypeScale()).toBe(1);
  });

  it('multiplies root rem scale and --mh-dt to yield the effective scale', () => {
    vi.stubGlobal('document', { documentElement: {} });
    vi.stubGlobal(
      'getComputedStyle',
      vi.fn(() => ({ fontSize: '24px', getPropertyValue: () => '1' }))
    );
    expect(dynamicTypeScale()).toBe(1.5);

    vi.stubGlobal(
      'getComputedStyle',
      vi.fn(() => ({ fontSize: '16px', getPropertyValue: () => '1.353' }))
    );
    expect(dynamicTypeScale()).toBe(1.353);
  });
});

describe('installDynamicType', () => {
  it('publishes the scale on iOS and clears it on cleanup', () => {
    const { setProperty, removeProperty, probe } = stubIos({ bodyPx: 21 });
    const cleanup = installDynamicType();
    expect(setProperty).toHaveBeenCalledWith('--mh-dt', '1.235');
    cleanup();
    expect(removeProperty).toHaveBeenCalledWith('--mh-dt');
    expect(probe.remove).toHaveBeenCalled();
  });

  it('re-measures when the app comes back to the foreground', () => {
    const { doc, setProperty, dispatch, setSize } = stubIos({ bodyPx: 17 });
    installDynamicType();
    setSize(23);
    doc.dispatchEvent(new Event('visibilitychange'));
    expect(setProperty).toHaveBeenLastCalledWith('--mh-dt', '1.353');
    const event = dispatch.mock.calls.map(([e]) => e).find((e) => e.type === DYNAMIC_TYPE_CHANGE);
    expect((event as Event & { detail?: unknown }).detail).toBe(1.353);
  });

  it('does nothing in an engine without the system font keywords', () => {
    const { setProperty } = stubIos({ bodyPx: 16, supportsFont: false });
    installDynamicType()();
    expect(setProperty).not.toHaveBeenCalled();
  });

  it('does nothing off iOS', () => {
    const { setProperty } = stubIos({ bodyPx: 21 });
    vi.stubGlobal('navigator', { userAgent: 'Mozilla/5.0 (X11; Linux x86_64)', maxTouchPoints: 0 });
    installDynamicType()();
    expect(setProperty).not.toHaveBeenCalled();
  });

  it('normalizes --mh-dt against rootPx / 16 when both root font size and body scale', () => {
    const { setProperty } = stubIos({ bodyPx: 25.5, rootPx: 24 });
    installDynamicType()();
    expect(setProperty).toHaveBeenCalledWith('--mh-dt', '1');
  });
});

function extractInlineScripts(html: string): string[] {
  const scripts: string[] = [];
  const openPrefix = '<script';
  const closeTag = '</script>';
  let cursor = 0;
  while (cursor < html.length) {
    const start = html.indexOf(openPrefix, cursor);
    if (start === -1) break;
    const bodyStart = html.indexOf('>', start + openPrefix.length);
    if (bodyStart === -1) break;
    const end = html.indexOf(closeTag, bodyStart + 1);
    if (end === -1) break;
    scripts.push(html.slice(bodyStart + 1, end));
    cursor = end + closeTag.length;
  }
  return scripts;
}

describe('app.html viewport and first-paint Dynamic Type', () => {
  const appHtml = readFileSync(new URL('../app.html', import.meta.url), 'utf8');

  it('keeps a scalable viewport without user-scalable=no or maximum-scale=1', () => {
    expect(appHtml).toContain(
      '<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover" />'
    );
    expect(appHtml).not.toMatch(/user-scalable\s*=\s*no/i);
    expect(appHtml).not.toMatch(/maximum-scale\s*=\s*1\b/i);
  });

  it('does not rewrite the viewport meta tag for MusicHoarderApp and clamps --mh-dt at 2.0', () => {
    const scripts = extractInlineScripts(appHtml);
    const bootScript = scripts[1];
    expect(bootScript).toBeDefined();

    const setViewportAttribute = vi.fn();
    const setProperty = vi.fn();
    const setRootAttribute = vi.fn();
    let probeFont = '';
    const probe = {
      style: {
        cssText: '',
        get font() {
          return probeFont;
        },
        set font(v: string) {
          probeFont = v;
        }
      },
      remove: vi.fn()
    };
    const doc = {
      documentElement: {
        classList: { add: vi.fn(), toggle: vi.fn() },
        style: { colorScheme: '', setProperty },
        setAttribute: setRootAttribute,
        appendChild: vi.fn()
      },
      querySelector: vi.fn((selector: string) =>
        selector === 'meta[name="viewport"]'
          ? { setAttribute: setViewportAttribute }
          : { setAttribute: vi.fn() }
      ),
      createElement: vi.fn(() => probe),
      write: vi.fn()
    };

    runInNewContext(bootScript!, {
      document: doc,
      navigator: {
        userAgent: `${IPHONE_UA} MusicHoarderApp`,
        maxTouchPoints: 5,
        standalone: false
      },
      localStorage: { getItem: () => null },
      matchMedia: () => ({ matches: false }),
      getComputedStyle: (el: unknown) =>
        el === probe ? { fontSize: '53px' } : { fontSize: '16px' }
    });

    expect(setRootAttribute).toHaveBeenCalledWith('data-mh-installed', '');
    expect(setViewportAttribute).not.toHaveBeenCalled();
    expect(setProperty).toHaveBeenCalledWith('--mh-dt', '2');
  });

  it('divides --mh-dt by rootPx / 16 in app.html to avoid double-scaling on iOS', () => {
    const scripts = extractInlineScripts(appHtml);
    const bootScript = scripts[1];
    expect(bootScript).toBeDefined();

    const setProperty = vi.fn();
    let probeFont = '';
    const probe = {
      style: {
        cssText: '',
        get font() {
          return probeFont;
        },
        set font(v: string) {
          probeFont = v;
        }
      },
      remove: vi.fn()
    };
    const doc = {
      documentElement: {
        classList: { add: vi.fn(), toggle: vi.fn() },
        style: { colorScheme: '', setProperty },
        setAttribute: vi.fn(),
        appendChild: vi.fn()
      },
      querySelector: vi.fn(() => ({ setAttribute: vi.fn() })),
      createElement: vi.fn(() => probe),
      write: vi.fn()
    };

    runInNewContext(bootScript!, {
      document: doc,
      navigator: {
        userAgent: IPHONE_UA,
        maxTouchPoints: 5,
        standalone: false
      },
      localStorage: { getItem: () => null },
      matchMedia: () => ({ matches: false }),
      getComputedStyle: (el: unknown) =>
        el === probe ? { fontSize: '25.5px' } : { fontSize: '24px' }
    });

    expect(setProperty).toHaveBeenCalledWith('--mh-dt', '1');
  });
});

import { flushSync } from 'svelte';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { hardwareMode } from '#lib/hardware/hardware-mode.svelte.ts';
import { glassActive, glassMode } from './glass-mode.svelte.ts';

const webgl2 = vi.hoisted(() => ({ works: true }));
vi.mock('./webgl2.ts', () => ({ webgl2Works: () => webgl2.works }));
vi.mock('#lib/hardware/behaviors/install.ts', () => ({ installHardware: vi.fn() }));

afterEach(() => {
  webgl2.works = true;
  glassMode.setEnabled(false);
  hardwareMode.setEnabled(false);
});

describe('glassMode', () => {
  it('draws glass once switched on', () => {
    expect(glassActive()).toBe(false);
    glassMode.setEnabled(true);
    expect(glassMode.enabled).toBe(true);
    expect(glassActive()).toBe(true);
  });

  it('gives way to the hardware skin and comes back when it is switched off', () => {
    glassMode.setEnabled(true);
    hardwareMode.setEnabled(true);
    expect(glassMode.enabled).toBe(true);
    expect(glassActive()).toBe(false);
    hardwareMode.setEnabled(false);
    expect(glassActive()).toBe(true);
  });

  it('leaves every control its own look where WebGL2 does not run', () => {
    webgl2.works = false;
    glassMode.setEnabled(true);
    expect(glassActive()).toBe(false);
  });

  it('is the look of the app and not of the public pages', () => {
    let route: string | null = '/(app)';
    vi.stubGlobal('localStorage', { getItem: () => 'on', setItem: vi.fn() });
    vi.stubGlobal('document', { documentElement: { toggleAttribute: vi.fn() } });
    vi.stubGlobal('matchMedia', () => ({ matches: false, addEventListener: vi.fn() }));
    glassMode.init(() => route);
    flushSync();
    vi.unstubAllGlobals();
    const drawnOn = (id: string | null) => {
      route = id;
      return glassActive();
    };
    expect(['/(app)/library', '/(app)', '/dev/glass-menu'].filter(drawnOn)).toHaveLength(3);
    expect(['/share/[token]', '/login', '/(marketing)/privacy', '/', null].filter(drawnOn)).toEqual(
      []
    );
    route = '/(app)';
  });
});

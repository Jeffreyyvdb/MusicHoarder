import { afterEach, describe, expect, it, vi } from 'vitest';
import { hardwareMode } from '#lib/hardware/hardware-mode.svelte.ts';
import { glassActive, glassMode } from './glass-mode.svelte.ts';

vi.mock('#lib/hardware/behaviors/install.ts', () => ({ installHardware: vi.fn() }));

afterEach(() => {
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
});

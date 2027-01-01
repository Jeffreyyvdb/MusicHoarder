import { beforeEach, describe, expect, it, vi } from 'vitest';
import { memoryStorage } from '#lib/testing/memory-storage.ts';

beforeEach(() => {
  vi.resetModules();
  vi.stubGlobal('window', { localStorage: memoryStorage() });
});

const load = async () => (await import('./rating-prefs.svelte.ts')).ratingPrefs;

describe('ratingPrefs', () => {
  it('is off until someone turns it on, and remembers the choice across reloads', async () => {
    const first = await load();
    expect(first.enabled).toBe(false);
    first.setEnabled(true);

    vi.resetModules();
    const second = await load();
    expect(second.enabled).toBe(true);
    second.setEnabled(false);

    vi.resetModules();
    expect((await load()).enabled).toBe(false);
  });
});

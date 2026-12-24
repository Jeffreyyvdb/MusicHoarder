import { beforeEach, describe, expect, it, vi } from 'vitest';

const getVersion = vi.fn<() => Promise<string>>();

vi.mock('#lib/api/version.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/api/version.ts')>()),
  getVersion: () => getVersion()
}));

beforeEach(() => {
  vi.resetModules();
  getVersion.mockReset();
});

const freshStore = () => import('./app-version.svelte');

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
}

describe('appVersionStore', () => {
  it('loads the version once and deduplicates concurrent ensureLoaded calls', async () => {
    let resolveVersion!: (value: string) => void;
    getVersion.mockReturnValue(
      new Promise<string>((resolve) => {
        resolveVersion = resolve;
      })
    );

    const { appVersionStore } = await freshStore();
    expect(appVersionStore.current).toBeNull();
    expect(appVersionStore.loaded).toBe(false);

    appVersionStore.ensureLoaded();
    appVersionStore.ensureLoaded();
    expect(getVersion).toHaveBeenCalledTimes(1);

    resolveVersion('3.1.4');
    await flushMicrotasks();

    expect(appVersionStore.current).toBe('3.1.4');
    expect(appVersionStore.loaded).toBe(true);

    appVersionStore.ensureLoaded();
    expect(getVersion).toHaveBeenCalledTimes(1);
  });

  it('keeps current null and stops retrying when getVersion fails or times out', async () => {
    getVersion.mockRejectedValue(new DOMException('Timed out', 'TimeoutError'));

    const { appVersionStore } = await freshStore();
    appVersionStore.ensureLoaded();
    await flushMicrotasks();

    expect(appVersionStore.current).toBeNull();
    expect(appVersionStore.loaded).toBe(true);

    appVersionStore.ensureLoaded();
    expect(getVersion).toHaveBeenCalledTimes(1);
  });
});

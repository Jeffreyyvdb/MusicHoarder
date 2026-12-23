import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const check = vi.hoisted(() => vi.fn<() => Promise<boolean>>());
vi.mock('$app/state', () => ({ updated: { check } }));

import { isNewBuildLive } from '#lib/app-update.ts';

describe('isNewBuildLive', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.stubGlobal('navigator', { onLine: true });
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    check.mockReset();
  });

  it('answers what the version check finds', async () => {
    check.mockResolvedValueOnce(true).mockResolvedValueOnce(false);
    expect(await isNewBuildLive()).toBe(true);
    expect(await isNewBuildLive()).toBe(false);
  });

  it('never suggests a refresh while offline, even when a deploy was already seen', async () => {
    vi.stubGlobal('navigator', { onLine: false });
    check.mockResolvedValue(true);
    expect(await isNewBuildLive()).toBe(false);
  });

  it('gives up on a check that never answers', async () => {
    check.mockReturnValue(new Promise(() => {}));
    const answer = isNewBuildLive();
    await vi.advanceTimersByTimeAsync(3_000);
    expect(await answer).toBe(false);
  });
});

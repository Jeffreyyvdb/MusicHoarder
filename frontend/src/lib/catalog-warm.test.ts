import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

const warmCatalogSong = vi.fn((_id: string) => Promise.resolve({ started: true }));
vi.mock('#lib/api-client.ts', () => ({ warmCatalogSong }));

const { warmCatalog, warmsOnIntent } = await import('#lib/catalog-warm.ts');

beforeEach(() => {
  vi.useFakeTimers();
  vi.advanceTimersByTime(60 * 60_000);
  warmCatalogSong.mockClear();
});
afterEach(() => vi.useRealTimers());

const pointer = (type: string, pointerType: string) =>
  Object.assign(new Event(type), { pointerType });

describe('warming a catalog song', () => {
  it('asks once while the answer is fresh, and again after it', () => {
    warmCatalog('1');
    warmCatalog('1');
    expect(warmCatalogSong).toHaveBeenCalledTimes(1);
    vi.advanceTimersByTime(31 * 60_000);
    warmCatalog('1');
    expect(warmCatalogSong).toHaveBeenCalledTimes(2);
  });

  it('asks again after a failure', async () => {
    warmCatalogSong.mockRejectedValueOnce(new Error('offline'));
    warmCatalog('2');
    await vi.advanceTimersByTimeAsync(0);
    warmCatalog('2');
    expect(warmCatalogSong).toHaveBeenCalledTimes(2);
  });

  it('asks again when the server was too busy to start', async () => {
    warmCatalogSong.mockResolvedValueOnce({ started: false });
    warmCatalog('4');
    await vi.advanceTimersByTimeAsync(0);
    warmCatalog('4');
    expect(warmCatalogSong).toHaveBeenCalledTimes(2);
  });

  it('waits for a mouse to rest on the row, and for nothing on a touch', () => {
    const row = new EventTarget() as HTMLElement;
    const detach = warmsOnIntent('3')(row);
    row.dispatchEvent(pointer('pointerenter', 'mouse'));
    row.dispatchEvent(pointer('pointerleave', 'mouse'));
    vi.advanceTimersByTime(1_000);
    expect(warmCatalogSong).not.toHaveBeenCalled();

    row.dispatchEvent(pointer('pointerdown', 'touch'));
    expect(warmCatalogSong).toHaveBeenCalledExactlyOnceWith('3');
    detach?.();
  });
});

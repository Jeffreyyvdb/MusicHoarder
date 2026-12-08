import { afterEach, describe, expect, it, vi } from 'vitest';
import { load } from './+layout';

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('root +layout.ts load', () => {
  it('returns null immediately on the client without fetching /api/version', async () => {
    vi.stubGlobal('window', {});
    const fetchMock = vi.fn(async () => Response.json({ version: '1.2.3' }));

    const result = await load({
      fetch: fetchMock
    } as unknown as Parameters<typeof load>[0]);

    expect(result).toEqual({ appVersion: null });
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('fetches /api/version during SSR when window is undefined', async () => {
    vi.stubGlobal('window', undefined);
    const fetchMock = vi.fn(async () => Response.json({ version: '2.4.0' }));

    const result = await load({
      fetch: fetchMock
    } as unknown as Parameters<typeof load>[0]);

    expect(result).toEqual({ appVersion: '2.4.0' });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('falls back to null during SSR when getVersion fails or times out', async () => {
    vi.stubGlobal('window', undefined);
    const fetchMock = vi.fn(async () => {
      throw new DOMException('Timed out', 'TimeoutError');
    });

    const result = await load({
      fetch: fetchMock
    } as unknown as Parameters<typeof load>[0]);

    expect(result).toEqual({ appVersion: null });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});

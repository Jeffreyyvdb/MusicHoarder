import { afterEach, describe, expect, it, vi } from 'vitest';
import { getVersion } from './api-client';

afterEach(() => {
  vi.restoreAllMocks();
});

describe('getVersion', () => {
  it('aborts a hanging request when timeoutMs elapses', async () => {
    const fetchMock = vi.fn(
      (_url: string, init?: RequestInit) =>
        new Promise<Response>((_resolve, reject) => {
          init?.signal?.addEventListener('abort', () => {
            const reason = init.signal?.reason;
            reject(
              reason instanceof Error ? reason : new DOMException('Timed out', 'TimeoutError')
            );
          });
        })
    );

    await expect(getVersion(fetchMock as unknown as typeof fetch, 20)).rejects.toThrow();
  });
});

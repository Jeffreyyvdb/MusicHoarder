import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, getVersion } from './api-client';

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

  it('throws a user-safe ApiError when the response is not ok', async () => {
    const fetchMock = vi.fn(async () => new Response(null, { status: 503 }));

    await expect(getVersion(fetchMock as unknown as typeof fetch)).rejects.toMatchObject({
      status: 503,
      path: '/api/version',
      message: 'The server is temporarily unavailable. Try again in a moment.'
    });
    await expect(getVersion(fetchMock as unknown as typeof fetch)).rejects.toBeInstanceOf(ApiError);
  });
});

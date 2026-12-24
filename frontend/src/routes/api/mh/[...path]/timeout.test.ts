import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

import { POST as post } from './+server.ts';

vi.mock('#lib/server/api-target.ts', () => ({ getApiBaseUrl: () => 'http://api.test' }));

beforeEach(() => vi.useFakeTimers());
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

/** The status of a POST the API answers after `minutes`. */
async function statusAfter(path: string, minutes: number): Promise<number> {
  vi.stubGlobal(
    'fetch',
    vi.fn(
      (_: string, { signal }: RequestInit) =>
        new Promise<Response>((resolve, reject) => {
          signal?.addEventListener('abort', () => reject(new Error('aborted')));
          setTimeout(() => resolve(Response.json({})), minutes * 60_000);
        })
    )
  );
  const url = new URL(`http://app.test/api/mh/${path}`);
  const event = {
    request: new Request(url, { method: 'POST' }),
    params: { path },
    url,
    locals: {}
  };
  const response = (post as unknown as (e: typeof event) => Promise<Response>)(event);
  await vi.advanceTimersByTimeAsync(minutes * 60_000);
  return (await response).status;
}

describe('how long the proxy waits for the API', () => {
  it('outlasts the statements that delete an account', async () => {
    expect(await statusAfter('api/people/1/erase', 12)).toBe(200);
    // Bun's own limit, which Node's fetch does not have.
    expect(vi.mocked(fetch).mock.calls[0][1]).toMatchObject({ timeout: false });
  });

  it('gives up on anything else that hangs', async () => {
    expect(await statusAfter('api/people/1/grants', 1)).toBe(504);
  });
});

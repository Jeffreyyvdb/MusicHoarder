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

describe('how much the proxy takes in', () => {
  async function send(path: string, body: Uint8Array<ArrayBuffer>) {
    const upstream = vi.fn((_: string, _init: RequestInit) => Promise.resolve(Response.json({})));
    vi.stubGlobal('fetch', upstream);
    const url = new URL(`http://app.test/api/mh/${path}`);
    const event = {
      request: new Request(url, { method: 'POST', body }),
      params: { path },
      url,
      locals: {}
    };
    const response = await (post as unknown as (e: typeof event) => Promise<Response>)(event);
    return { status: response.status, upstream };
  }

  it('refuses a body over 11 MB', async () => {
    const { status, upstream } = await send('api/playlists', new Uint8Array(11 * 1024 * 1024 + 1));
    expect(status).toBe(413);
    expect(upstream).not.toHaveBeenCalled();
  });

  it('passes a song upload on as a stream, whatever its size', async () => {
    const { status, upstream } = await send('api/import/upload', new Uint8Array(12 * 1024 * 1024));
    expect(status).toBe(200);
    expect(upstream.mock.calls[0][1].body).toBeInstanceOf(ReadableStream);
  });
});

import * as fc from 'fast-check';
import { afterEach, describe, expect, it, vi } from 'vitest';

import { GET } from './+server.ts';

vi.mock('#lib/server/api-target.ts', () => ({ getApiBaseUrl: () => 'http://api.test' }));

afterEach(() => {
  vi.unstubAllGlobals();
  vi.resetModules();
});

const HOP_BY_HOP = ['transfer-encoding', 'connection', 'keep-alive', 'proxy-connection', 'upgrade'];

/** Calls the proxy as SvelteKit would, with the API's answer stubbed. */
async function proxied(upstream: Response, acceptEncoding = 'identity'): Promise<Response> {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => upstream)
  );
  const url = new URL('http://app.test/api/mh/songs/1/stream');
  const event = {
    request: new Request(url, { headers: { 'accept-encoding': acceptEncoding } }),
    params: { path: 'songs/1/stream' },
    url,
    locals: {}
  };
  const handle = GET as unknown as (e: typeof event) => Promise<Response>;
  return handle(event);
}

/** A Response whose headers hold exactly these pairs, as `fetch` would hand them over. */
function upstreamWith(status: number, headers: [string, string][], body: string | null) {
  const response = new Response(body, { status });
  for (const [name, value] of headers) response.headers.set(name, value);
  return response;
}

describe('API proxy', () => {
  it('never forwards a hop-by-hop header, and keeps the others (a04765d0)', async () => {
    const endToEnd = fc.constantFrom<[string, string]>(
      ['cache-control', 'private, max-age=60'],
      ['etag', '"abc"'],
      ['accept-ranges', 'bytes'],
      ['x-request-id', 'r1']
    );
    await fc.assert(
      fc.asyncProperty(
        fc.subarray(HOP_BY_HOP),
        fc.uniqueArray(endToEnd, { selector: ([name]) => name }),
        fc.constantFrom(200, 404, 500),
        async (hop, kept, status) => {
          const response = await proxied(
            upstreamWith(
              status,
              [...hop.map((name): [string, string] => [name, 'x']), ...kept],
              'body'
            )
          );
          for (const name of HOP_BY_HOP) expect(response.headers.has(name)).toBe(false);
          for (const [name, value] of kept) expect(response.headers.get(name)).toBe(value);
        }
      )
    );
  });

  it('passes an unencoded body’s length through, and drops it with the encoding it described (#435)', async () => {
    await fc.assert(
      fc.asyncProperty(
        fc.stringMatching(/^[a-z]{1,200}$/),
        fc.constantFrom('audio/mpeg', 'audio/flac', 'image/jpeg', 'text/plain'),
        fc.option(fc.constantFrom('gzip', 'br', 'deflate'), { nil: null }),
        fc.constantFrom(200, 206),
        async (body, type, encoding, status) => {
          const headers: [string, string][] = [
            ['content-type', type],
            ['content-length', String(body.length)]
          ];
          if (encoding) headers.push(['content-encoding', encoding]);
          const response = await proxied(upstreamWith(status, headers, body));
          if (encoding) {
            expect(response.headers.has('content-length')).toBe(false);
            expect(response.headers.has('content-encoding')).toBe(false);
          } else {
            expect(response.headers.get('content-length')).toBe(String(body.length));
          }
        }
      )
    );
  });

  it('on Bun, passes a body the API compressed through as it is, with the headers that describe it', async () => {
    vi.stubGlobal('Bun', {});
    vi.resetModules();
    const { GET: onBun } = await import('./+server.ts');
    const fetched = vi.fn(async (_target: string, _init: RequestInit) =>
      upstreamWith(
        200,
        [
          ['content-type', 'application/json'],
          ['content-encoding', 'br'],
          ['content-length', '10']
        ],
        'compressed'
      )
    );
    vi.stubGlobal('fetch', fetched);
    const url = new URL('http://app.test/api/mh/songs');
    const response = await (onBun as unknown as (e: unknown) => Promise<Response>)({
      request: new Request(url, { headers: { 'accept-encoding': 'gzip, br' } }),
      params: { path: 'songs' },
      url,
      locals: {}
    });

    expect(fetched.mock.calls[0][1]).toMatchObject({ decompress: false });
    expect(response.headers.get('content-encoding')).toBe('br');
    expect(response.headers.get('content-length')).toBe('10');
    expect(await response.text()).toBe('compressed');
  });

  it('cancels a read whose client left before the headers arrived, but lets a write finish', async () => {
    for (const [method, cancelled] of [
      ['GET', true],
      ['POST', false]
    ] as const) {
      const client = new AbortController();
      const upstream = Promise.withResolvers<AbortSignal>();
      const answer = Promise.withResolvers<Response>();
      vi.stubGlobal(
        'fetch',
        vi.fn((_target: string, init: RequestInit) => {
          init.signal!.addEventListener('abort', () => answer.reject(init.signal!.reason));
          upstream.resolve(init.signal!);
          return answer.promise;
        })
      );
      const url = new URL('http://app.test/api/mh/songs/1/stream');
      const handle = GET as unknown as (e: unknown) => Promise<Response>;
      const response = handle({
        request: new Request(url, { method, signal: client.signal }),
        params: { path: 'songs/1/stream' },
        url,
        locals: {}
      });

      const signal = await upstream.promise;
      expect(signal.aborted).toBe(false);
      client.abort();
      expect(signal.aborted).toBe(cancelled);
      answer.resolve(new Response('done'));
      expect((await response).status).toBe(cancelled ? 504 : 200);
    }
  });
});

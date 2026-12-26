import type { RequestHandler } from './$types';
import { getApiBaseUrl } from '#lib/server/api-target.ts';
import { readBytesCapped } from '#lib/server/csp-report.ts';
import { compressBody, pickProxyEncoding } from '#lib/server/proxy-compression.ts';
import { browserLocation } from '#lib/server/proxy-location.ts';
import { resumableBody } from '#lib/server/resumable-body.ts';

function buildTargetUrl(pathSegments: string, search: string): string {
  const base = getApiBaseUrl().replace(/\/$/, '');
  return `${base}/${pathSegments}${search}`;
}

/**
 * Production runs on Bun, whose `fetch` can hand over a compressed body as it is. The API compresses
 * the library lists once and keeps the result; decoding tens of megabytes here to compress them again
 * for every client was most of what sending an unchanged list cost. Node's `fetch` (vitest, `vite
 * dev`) has no such option and always decodes.
 */
const KEEPS_ENCODING = 'Bun' in globalThis;

/** The largest body any route but the song upload takes: a 10 MB cover, plus its form fields. */
const MAX_BODY_BYTES = 11 * 1024 * 1024;

/** Pauses before a read is sent again after its connection failed: the API behind it was replaced. */
const RECONNECT_DELAYS_MS = [100, 400];

/**
 * Aborted when this server is told to stop. A stopping server finishes the songs it is sending,
 * which can take minutes (SHUTDOWN_TIMEOUT). An event stream never finishes, so it is ended at once:
 * its page reconnects, to the server that took over.
 */
const stopping = new AbortController();
process.once('SIGTERM', () => stopping.abort());

function untilStopping(body: ReadableStream<Uint8Array>): ReadableStream<Uint8Array> {
  return body.pipeThrough(new TransformStream(), { signal: stopping.signal });
}

async function proxy(
  request: Request,
  pathSegments: string,
  search: string,
  requestId: string | undefined
): Promise<Response> {
  const target = buildTargetUrl(pathSegments, search);
  const method = request.method.toUpperCase();
  const shouldForwardBody = method !== 'GET' && method !== 'HEAD';

  const headers = new Headers(request.headers);
  headers.delete('host');
  // The id this request is logged under here (#lib/server/looping), so the API logs it too and a
  // problem report's network entry leads to both halves.
  if (requestId) headers.set('x-request-id', requestId);

  // Bound the time-to-headers, not the body stream: abort if the API hasn't returned
  // response headers within the window, then clear the timer the moment it does. This keeps
  // the long-lived SSE progress feed (/api/enrichment/progress) streaming after headers
  // arrive, while preventing a busy API from making the proxy pend indefinitely.
  //
  // AI lyrics transcription and pronunciation/translation are deliberate long-running synchronous
  // actions (ffmpeg + Whisper, or chunked LLM calls), so they get a much longer window — each is
  // bounded server-side by its own TimeoutSeconds. Aborting early would also cancel the API-side work.
  // Finding a catalog track's full song runs yt-dlp, which took 12 s cold; the API bounds it at 90 s.
  const isLongRunning =
    pathSegments.endsWith('/lyrics/transcribe') ||
    pathSegments.endsWith('/lyrics/translate') ||
    pathSegments.startsWith('api/catalog/full/');
  // Deleting an account is several statements, each of which the API gives 5 minutes (AccountEraser). It
  // goes on when nobody waits for it, but then the page cannot say that it worked.
  const isErasing = pathSegments.endsWith('/erase');
  // A song file of up to 300 MB. It is passed on as it arrives, so this window covers the sending too.
  const isUploading = method === 'POST' && pathSegments === 'api/import/upload';
  const timeoutMs = isUploading
    ? 1_800_000
    : isErasing
      ? 900_000
      : isLongRunning
        ? 240_000
        : 10_000;

  const send = async (requestHeaders: Headers, body?: BodyInit | null): Promise<Response> => {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), timeoutMs);
    // A client that leaves before the headers arrive takes its read with it, so a skipped track does
    // not keep the API working. A write is left to finish: the page that sent it may just have closed.
    // Half a song file is no use, so an upload stops with its page.
    const signal =
      shouldForwardBody && !isUploading
        ? controller.signal
        : AbortSignal.any([controller.signal, request.signal]);
    try {
      for (let attempt = 0; ; attempt += 1) {
        try {
          return await fetch(target, {
            method,
            headers: requestHeaders,
            body,
            cache: 'no-store',
            // 'manual' so a 3xx from the API (the artist-portrait redirect to the CDN, the Spotify
            // connect hand-off) is passed to the browser as-is instead of Node following it, downloading
            // the full-res image server-side and re-streaming it through this process — while also
            // dropping the upstream Cache-Control that lets the browser cache the redirect.
            redirect: 'manual',
            signal,
            ...(KEEPS_ENCODING ? { decompress: false } : {}),
            // Bun gives up on a silent connection after 5 minutes of its own accord.
            ...(isErasing || isUploading ? { timeout: false } : {}),
            ...(isUploading ? { duplex: 'half' } : {})
          });
        } catch (error) {
          // A write may have reached the API before the connection failed, so only a read is repeated.
          if (shouldForwardBody || signal.aborted || attempt >= RECONNECT_DELAYS_MS.length) {
            throw error;
          }
          await new Promise((resolve) => setTimeout(resolve, RECONNECT_DELAYS_MS[attempt]));
        }
      }
    } finally {
      clearTimeout(timeout);
    }
  };

  let response: Response;
  try {
    let body: BodyInit | null | undefined;
    if (isUploading) {
      body = request.body;
    } else if (shouldForwardBody) {
      body = await readBytesCapped(request, MAX_BODY_BYTES);
      if (body === null) return new Response(null, { status: 413 });
    }
    response = await send(headers, body);
  } catch {
    return new Response(null, { status: 504 });
  }

  // A redirect the API meant for the browser (e.g. /api/artists/image → CDN portrait): forward
  // the status, Location and cache headers, with no body of our own.
  const location = response.headers.get('location');
  if (response.status >= 300 && response.status < 400 && location) {
    const redirectHeaders = new Headers();
    redirectHeaders.set('location', browserLocation(location, target));
    for (const header of ['cache-control', 'etag', 'vary']) {
      const value = response.headers.get(header);
      if (value) redirectHeaders.set(header, value);
    }
    for (const value of response.headers.getSetCookie?.() ?? []) {
      redirectHeaders.append('set-cookie', value);
    }
    return new Response(null, {
      status: response.status,
      statusText: response.statusText,
      headers: redirectHeaders
    });
  }

  const responseHeaders = new Headers(response.headers);
  // Node's `fetch` has already decoded a compressed body, so both headers describe bytes the client will
  // never see. When the API sent no encoding at all, the body is passed through untouched and
  // `content-length` is exactly right — and worth keeping: it is how a progressive media player
  // learns a stream's size, and without it ExoPlayer cannot derive a seek position in a constant
  // bitrate MP3 (nor a duration), which left the Android player's scrubber unable to move.
  if (!KEEPS_ENCODING && response.headers.has('content-encoding')) {
    responseHeaders.delete('content-encoding');
    responseHeaders.delete('content-length');
  }
  // Hop-by-hop / connection-specific headers — forbidden under HTTP/2, which the
  // dev server now uses since Aspire serves the frontend over HTTPS.
  responseHeaders.delete('transfer-encoding');
  responseHeaders.delete('connection');
  responseHeaders.delete('keep-alive');
  responseHeaders.delete('proxy-connection');
  responseHeaders.delete('upgrade');

  // The API sends JSON as it is; compress it here so a deployment with no CDN in front does not
  // put the whole song list on the wire. Decided after the headers above, which describe the body
  // the proxy now holds.
  const encoding = response.body
    ? pickProxyEncoding(request.headers, response.status, responseHeaders)
    : null;
  if (encoding) {
    responseHeaders.set('content-encoding', encoding);
    responseHeaders.delete('content-length');
    responseHeaders.append('vary', 'Accept-Encoding');
  }

  return new Response(encoding ? compressBody(response.body!, encoding) : plainBody(), {
    status: response.status,
    statusText: response.statusText,
    headers: responseHeaders
  });

  function plainBody(): ReadableStream<Uint8Array> | null {
    if (response.body && response.headers.get('content-type')?.startsWith('text/event-stream')) {
      return untilStopping(response.body);
    }
    if (method !== 'GET') return response.body;
    return resumableBody(
      response,
      (range) => {
        const rest = new Headers(headers);
        for (const name of ['if-none-match', 'if-modified-since', 'if-range']) rest.delete(name);
        rest.set('range', range);
        return send(rest);
      },
      request.signal
    );
  }
}

const handler: RequestHandler = async ({ request, params, url, locals }) => {
  // `vite dev` only (not a build, not the unit tests, which run without SvelteKit).
  if (import.meta.env.DEV && import.meta.env.MODE === 'development') {
    const response = await devDataProxy(request, params.path ?? '', url.search, locals.requestId);
    if (response) return response;
  }
  return proxy(request, params.path ?? '', url.search, locals.requestId);
};

/**
 * `vite dev` only: serve the library under one of the stress sets in `#lib/server/dev-data`
 * (chosen by the dev data switch's cookie). Undefined means "proxy as usual".
 */
async function devDataProxy(
  request: Request,
  path: string,
  search: string,
  requestId: string | undefined
): Promise<Response | undefined> {
  const { applyDevDataset, devDatasetFrom, devRewritePath, isDevDataPath } =
    await import('#lib/server/dev-data.ts');
  const dataset = devDatasetFrom(request.headers.get('cookie'));
  if (dataset === 'demo') return undefined;
  const rewritten = devRewritePath(path);
  if (rewritten.status) return new Response(null, { status: rewritten.status });
  if (request.method !== 'GET' || !isDevDataPath(path)) {
    return rewritten.path === path ? undefined : proxy(request, rewritten.path, search, requestId);
  }
  // Both responses are needed to keep songs and albums consistent; ask for each without a tag.
  const headers = new Headers(request.headers);
  headers.delete('if-none-match');
  headers.set('accept-encoding', 'identity');
  const read = async (p: string, q: string) =>
    (await (await proxy(new Request(request.url, { headers }), p, q, requestId)).json()) as {
      songs?: never[];
      albums?: never[];
    };
  const [songs, albums] = await Promise.all([
    read('songs', '?includeDeleted=false'),
    read('api/albums', '')
  ]);
  const body = applyDevDataset(dataset, path, path === 'songs' ? songs : albums, {
    ...songs,
    ...albums
  });
  return Response.json(body, { headers: { 'cache-control': 'no-store' } });
}

export const GET = handler;
export const POST = handler;
export const PUT = handler;
export const PATCH = handler;
export const DELETE = handler;

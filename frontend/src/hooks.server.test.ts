import { describe, expect, it, vi } from 'vitest';
import type { RequestEvent } from '@sveltejs/kit';
import { handle } from './hooks.server';
import { LIBRARY_PRELOAD_LINK } from '#lib/server/library-preload.ts';

vi.mock('$app/env/public', () => ({
  PUBLIC_ANALYTICS_ENABLED: undefined,
  PUBLIC_UMAMI_SRC: undefined,
  PUBLIC_UMAMI_WEBSITE_ID: undefined,
  PUBLIC_UMAMI_RECORDER_SRC: undefined,
  PUBLIC_LOOPING_URL: undefined
}));

vi.mock('$app/env/private', () => ({
  WEBMCP_ORIGIN_TRIAL_TOKEN: undefined
}));

const SITE = 'https://musichoarder.app';

interface EventExtras {
  /** SvelteKit's `route.id` for the matched route; null (no match) by default. */
  routeId?: string | null;
  headers?: Record<string, string>;
}

/** Minimal stand-in for the parts of `RequestEvent` the hook actually reads. */
function makeEvent(path: string, accept?: string | null, extras: EventExtras = {}): RequestEvent {
  const headers = new Headers(extras.headers);
  if (accept) headers.set('accept', accept);
  return {
    url: new URL(`${SITE}${path}`),
    request: new Request(`${SITE}${path}`, { headers }),
    route: { id: extras.routeId ?? null },
    locals: {}
  } as unknown as RequestEvent;
}

function htmlResponse(status = 200, headers: Record<string, string> = {}) {
  return new Response('<!doctype html><title>page</title>', {
    status,
    headers: { 'Content-Type': 'text/html', ...headers }
  });
}

async function run(
  path: string,
  accept?: string | null,
  resolved: Response = htmlResponse(),
  extras: EventExtras = {}
): Promise<{ response: Response; resolve: ReturnType<typeof vi.fn> }> {
  const resolve = vi.fn(async () => resolved);
  const response = await handle({
    event: makeEvent(path, accept, extras),
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    resolve: resolve as any
  });
  return { response, resolve };
}

describe('markdown content negotiation', () => {
  it('serves markdown from the canonical URL when the agent asks for it', async () => {
    const { response, resolve } = await run('/', 'text/markdown');

    expect(response.status).toBe(200);
    expect(response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
    expect(response.headers.get('vary')).toBe('Accept');
    await expect(response.text()).resolves.toContain('# MusicHoarder');
    // Short-circuited: SvelteKit never rendered the page.
    expect(resolve).not.toHaveBeenCalled();
  });

  it.each(['/about', '/contact', '/privacy', '/delete-account'])(
    'serves markdown for %s',
    async (path) => {
      const { response } = await run(path, 'text/markdown');
      expect(response.status).toBe(200);
      expect(response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
      await expect(response.text()).resolves.toContain('# ');
    }
  );

  it('serves markdown from the .md sibling whatever the Accept header says', async () => {
    const { response, resolve } = await run('/about.md', 'text/html');

    expect(response.status).toBe(200);
    expect(response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
    expect(response.headers.get('vary')).toBe('Accept');
    expect(resolve).not.toHaveBeenCalled();
  });

  it('keeps HTML for browsers, and advertises the markdown sibling', async () => {
    const { response } = await run(
      '/about',
      'text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8'
    );

    expect(response.status).toBe(200);
    expect(response.headers.get('content-type')).toBe('text/html');
    expect(response.headers.get('vary')).toBe('Accept');
    expect(response.headers.get('link')).toBe('</about.md>; rel="alternate"; type="text/markdown"');
  });

  it('appends to the preload Link header SvelteKit already set instead of replacing it', async () => {
    const { response } = await run(
      '/',
      'text/html',
      htmlResponse(200, { Link: '<x.css>; rel="preload"' })
    );

    expect(response.headers.get('link')).toBe(
      '<x.css>; rel="preload", </index.md>; rel="alternate"; type="text/markdown"'
    );
  });

  it('honours q-values when picking a representation', async () => {
    const markdownWins = await run('/about', 'text/html;q=0.3, text/markdown;q=0.9');
    expect(markdownWins.response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');

    const htmlWins = await run('/about', 'text/html;q=0.9, text/markdown;q=0.3');
    expect(htmlWins.response.headers.get('content-type')).toBe('text/html');
  });

  it('answers 406 when the client accepts neither representation', async () => {
    const { response, resolve } = await run('/about', 'application/pdf');

    expect(response.status).toBe(406);
    expect(response.headers.get('vary')).toBe('Accept');
    expect(resolve).not.toHaveBeenCalled();
  });

  it('leaves the API proxy alone — no negotiation, no 406, no Vary', async () => {
    const json = new Response('{"error":"not_found"}', {
      status: 404,
      headers: { 'Content-Type': 'application/json' }
    });
    const { response } = await run('/api/mh/songs/unknown', 'application/json', json);

    expect(response.status).toBe(404);
    expect(response.headers.get('content-type')).toBe('application/json');
    expect(response.headers.get('vary')).toBeNull();
    await expect(response.text()).resolves.toBe('{"error":"not_found"}');
  });

  it('does not negotiate on application routes that have no markdown twin', async () => {
    const { response, resolve } = await run('/library', 'application/pdf');

    expect(response.status).toBe(200);
    expect(resolve).toHaveBeenCalled();
  });
});

describe('agent-friendly 404', () => {
  it('returns a real 404 with a markdown map for a client that sends a bare wildcard', async () => {
    const { response } = await run('/no-such-page', '*/*', htmlResponse(404));

    expect(response.status).toBe(404);
    expect(response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
    expect(response.headers.get('vary')).toBe('Accept');

    const body = await response.text();
    expect(body).toContain('# 404');
    expect(body).toContain('/no-such-page');
    expect(body).toContain(`${SITE}/sitemap.xml`);
    expect(body).toContain(`${SITE}/llms.txt`);
  });

  it('returns the markdown map when no Accept header is sent at all', async () => {
    const { response } = await run('/no-such-page', null, htmlResponse(404));
    expect(response.status).toBe(404);
    expect(response.headers.get('content-type')).toBe('text/markdown; charset=utf-8');
  });

  it('keeps the styled error page for a browser', async () => {
    const { response } = await run(
      '/no-such-page',
      'text/html,application/xhtml+xml,*/*;q=0.8',
      htmlResponse(404)
    );

    expect(response.status).toBe(404);
    expect(response.headers.get('content-type')).toBe('text/html');
    await expect(response.text()).resolves.toContain('<!doctype html>');
  });

  it('never rewrites a non-HTML 404 produced by a route handler', async () => {
    const json = new Response('null', {
      status: 404,
      headers: { 'Content-Type': 'application/json' }
    });
    const { response } = await run('/some/endpoint', '*/*', json);

    expect(response.headers.get('content-type')).toBe('application/json');
    await expect(response.text()).resolves.toBe('null');
  });

  it('404s an unknown .md path instead of inventing a markdown body', async () => {
    const { response } = await run('/nope.md', '*/*', htmlResponse(404));

    expect(response.status).toBe(404);
    await expect(response.text()).resolves.toContain('# 404');
  });
});

describe('security headers', () => {
  it('are set on every response the hook returns', async () => {
    const { response } = await run('/', 'text/html');
    expect(response.headers.get('X-Content-Type-Options')).toBe('nosniff');
    expect(response.headers.get('Content-Security-Policy')).toBe("frame-ancestors 'none'");
  });

  it('are set on a response whose headers cannot change', async () => {
    const immutable = Response.redirect('https://musichoarder.app/login', 302);
    const { response } = await run('/somewhere', 'text/html', immutable);
    expect(response.status).toBe(302);
    expect(response.headers.get('Location')).toBe('https://musichoarder.app/login');
    expect(response.headers.get('X-Frame-Options')).toBe('DENY');
  });
});

describe('library preload', () => {
  const CHROME =
    'Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/142.0.0.0 Safari/537.36';
  const SAFARI_IPHONE =
    'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1';
  const signedIn = (userAgent: string): EventExtras => ({
    routeId: '/(app)/overview',
    headers: { cookie: 'mh_session=abc', 'user-agent': userAgent }
  });

  it('preloads the library with a signed-in (app) document in Chromium', async () => {
    const { response } = await run('/overview', 'text/html', htmlResponse(), signedIn(CHROME));
    expect(response.headers.get('link')).toBe(LIBRARY_PRELOAD_LINK);
  });

  it('appends to the Link header SvelteKit already set', async () => {
    const { response } = await run(
      '/overview',
      'text/html',
      htmlResponse(200, { Link: '</_app/immutable/entry/start.js>; rel="modulepreload"' }),
      signedIn(CHROME)
    );
    expect(response.headers.get('link')).toBe(
      `</_app/immutable/entry/start.js>; rel="modulepreload", ${LIBRARY_PRELOAD_LINK}`
    );
  });

  it('leaves WebKit alone, which would download the library twice', async () => {
    const { response } = await run(
      '/overview',
      'text/html',
      htmlResponse(),
      signedIn(SAFARI_IPHONE)
    );
    expect(response.headers.get('link')).toBeNull();
  });

  it("passes the auth gate's redirect through untouched", async () => {
    const redirect = Response.redirect('https://musichoarder.app/login', 303);
    const { response } = await run('/overview', 'text/html', redirect, signedIn(CHROME));
    expect(response.status).toBe(303);
    expect(response.headers.get('link')).toBeNull();
  });
});

describe('SSR page fills', () => {
  it('hoists data-mh-skin="hardware" onto <html> for hardware-skinned share links', async () => {
    const { resolve } = await run('/share/tok', 'text/html');
    const opts = resolve.mock.calls[0]?.[1] as {
      transformPageChunk?: (input: { html: string; done: boolean }) => Promise<string> | string;
    };
    expect(opts?.transformPageChunk).toBeTypeOf('function');

    const hardwareHtml = await opts.transformPageChunk!({
      html: '<!doctype html><html lang="en"><head><link data-mh-share-skin="hardware" /></head></html>',
      done: true
    });
    expect(hardwareHtml).toContain('<html data-mh-skin="hardware" lang="en">');

    const plainHtml = await opts.transformPageChunk!({
      html: '<!doctype html><html lang="en"><head></head></html>',
      done: true
    });
    expect(plainHtml).toContain('<html lang="en">');
    expect(plainHtml).not.toContain('data-mh-skin="hardware"');
  });
});

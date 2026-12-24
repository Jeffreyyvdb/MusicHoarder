import type { Handle } from '@sveltejs/kit/hooks';
import type { RequestEvent } from '@sveltejs/kit';
import { loopingHandle, loopingHandleError } from '#lib/server/looping.ts';
import {
  appendVaryAccept,
  explicitlyAcceptsHtml,
  preferredType
} from '#lib/server/content-negotiation.ts';
import { resolveSiteUrl } from '#lib/server/site-url.ts';
import {
  appendLink,
  LIBRARY_PRELOAD_LINK,
  shouldPreloadLibrary
} from '#lib/server/library-preload.ts';
import { applySecurityHeaders, originOf, requestIsHttps } from '#lib/server/security-headers.ts';
import {
  PUBLIC_ANALYTICS_ENABLED,
  PUBLIC_LOOPING_URL,
  PUBLIC_UMAMI_RECORDER_SRC,
  PUBLIC_UMAMI_SRC,
  PUBLIC_UMAMI_WEBSITE_ID
} from '$app/env/public';
import { analyticsConfigured } from '#lib/analytics/config.ts';
import { WEBMCP_ORIGIN_TRIAL_TOKEN } from '$app/env/private';
import {
  canonicalizePath,
  isMarkdownUrl,
  markdownFor,
  markdownSiblingPath,
  notFoundMarkdown
} from '#lib/content/site-markdown.ts';
import {
  SKIN_STYLESHEET_HREF,
  SKIN_STYLESHEET_PLACEHOLDER
} from '#lib/hardware/skin-stylesheet.ts';

const MARKDOWN_TYPE = 'text/markdown; charset=utf-8';

/** The representations a negotiable URL can produce, best-default first. */
const PRODUCES = ['text/html', 'text/markdown'];

/**
 * Every response: a request id first (`#lib/server/looping`: the `x-request-id` header, on every
 * log line, and forwarded to the API by the proxy, so a Looping problem report leads to the logs),
 * then the security headers (`#lib/server/security-headers`) over the negotiation below.
 */
export const handle: Handle = (input) =>
  requestIds({ event: input.event, resolve: () => withSecurityHeaders(input) });

// Composed by hand rather than with `sequence`, which needs SvelteKit's request store and so cannot
// run under the hook's unit tests.
const requestIds = loopingHandle<RequestEvent>({ ignorePaths: ['/api/health'] });

/** Logs an unexpected error with the id of the request it broke. */
export const handleError = loopingHandleError;

async function withSecurityHeaders(input: Parameters<Handle>[0]): Promise<Response> {
  const response = await negotiate({ ...input, resolve: withPageFills(input.resolve) });
  const { url, request } = input.event;
  const context = {
    https: requestIsHttps(url, request.headers.get('x-forwarded-proto')),
    hostname: url.hostname,
    analyticsOrigins: ANALYTICS_ORIGINS,
    originTrials: ORIGIN_TRIALS
  };
  try {
    applySecurityHeaders(response.headers, context);
    return response;
  } catch {
    // A response passed through from fetch() has immutable headers; copy it once.
    const copy = new Response(response.body, response);
    applySecurityHeaders(copy.headers, context);
    return copy;
  }
}

/**
 * Fills app.html's own placeholders on every page render. Today one: the hashed URL of the
 * hardware skin's stylesheet, which the first-paint script requests only when the skin is on
 * (`#lib/hardware/skin-stylesheet`).
 */
function withPageFills(
  resolve: Parameters<Handle>[0]['resolve']
): Parameters<Handle>[0]['resolve'] {
  return (event, opts) =>
    resolve(event, {
      ...opts,
      transformPageChunk: async (chunk) => {
        let html = opts?.transformPageChunk ? await opts.transformPageChunk(chunk) : chunk.html;
        if (!html) return html;
        html = html.replace(SKIN_STYLESHEET_PLACEHOLDER, SKIN_STYLESHEET_HREF);
        // A share link created with SPEC-01 on emits `data-mh-share-skin="hardware"` on its SSR
        // stylesheet link; hoist `data-mh-skin="hardware"` onto <html> so the first paint (and
        // no-JS visitors) render the hardware skin immediately with no layout flash.
        if (html.includes('data-mh-share-skin="hardware"')) {
          html = html.replace('<html ', '<html data-mh-skin="hardware" ');
        }
        return html;
      }
    });
}

/**
 * The third-party script origins, for the CSP: Umami's, and the Looping inbox (#lib/looping), whose
 * widget is fetched from it and posts reports back to it. The env is read once at start, so this is
 * computed once.
 */
const ANALYTICS_ORIGINS: string[] = [
  ...new Set(
    [
      ...(analyticsConfigured({
        enabled: PUBLIC_ANALYTICS_ENABLED,
        src: PUBLIC_UMAMI_SRC,
        websiteId: PUBLIC_UMAMI_WEBSITE_ID
      })
        ? [originOf(PUBLIC_UMAMI_SRC), originOf(PUBLIC_UMAMI_RECORDER_SRC)]
        : []),
      originOf(PUBLIC_LOOPING_URL)
    ].filter((o): o is string => o !== null)
  )
];

/**
 * Origin-trial tokens, read once at start. Today only WebMCP's (`#lib/webmcp`): Chrome exposes the
 * API to a page only while its origin carries a valid token. Several may be given, comma-separated.
 */
const ORIGIN_TRIALS: string[] = (WEBMCP_ORIGIN_TRIAL_TOKEN ?? '')
  .split(',')
  .map((token) => token.trim())
  .filter((token) => token.length > 0);

/**
 * Markdown content negotiation for agents (acceptmarkdown.com) plus an agent-recoverable 404.
 *
 * Two rules keep this from touching the application:
 *
 *  1. Strict negotiation — including the `406` — only runs for paths that actually have a Markdown
 *     representation (`markdownFor` returns non-null). `/api/mh/*` asks for `application/json`, and
 *     a `406` there would break the whole app; those requests fall straight through untouched.
 *  2. The Markdown 404 body only replaces SvelteKit's own HTML page-404, never a route handler's
 *     JSON 404 (the API proxy relays upstream 404s that the frontend parses).
 */
const negotiate: Handle = async ({ event, resolve }) => {
  const siteUrl = resolveSiteUrl();
  const pathname = event.url.pathname;
  const accept = event.request.headers.get('accept');
  const markdown = markdownFor(pathname, siteUrl);

  // Explicit `.md` URL: always Markdown, whatever the Accept header says. This is what
  // `Link: rel="alternate"` points at, and crawlers following it may send no Accept at all.
  if (isMarkdownUrl(pathname)) {
    if (markdown) return markdownResponse(markdown);
    return agentFriendly404(await resolve(event), siteUrl, pathname, accept);
  }

  if (markdown) {
    const chosen = preferredType(accept, PRODUCES);

    // The client accepts neither representation this resource can produce.
    if (chosen === null) return notAcceptable();
    if (chosen === 'text/markdown') return markdownResponse(markdown);
  }

  const response = await resolve(event);

  if (response.status === 404) return agentFriendly404(response, siteUrl, pathname, accept);

  // An (app) page: start the library download with the document (`#lib/server/library-preload`).
  if (
    shouldPreloadLibrary({
      method: event.request.method,
      routeId: event.route.id,
      cookieHeader: event.request.headers.get('cookie'),
      userAgent: event.request.headers.get('user-agent'),
      status: response.status,
      contentType: response.headers.get('content-type')
    })
  ) {
    appendLink(response.headers, LIBRARY_PRELOAD_LINK);
  }

  // HTML variant of a negotiable URL: advertise the Markdown sibling and vary on Accept, so a CDN
  // cannot hand a cached HTML variant to an agent that asked for Markdown.
  if (markdown) {
    appendVaryAccept(response.headers);
    const canonical = canonicalizePath(pathname);
    appendLink(
      response.headers,
      `<${markdownSiblingPath(canonical)}>; rel="alternate"; type="text/markdown"`
    );
  }

  return response;
};

function markdownResponse(body: string, status = 200): Response {
  const response = new Response(body, { status, headers: { 'Content-Type': MARKDOWN_TYPE } });
  appendVaryAccept(response.headers);
  return response;
}

function notAcceptable(): Response {
  const response = new Response(
    'Not Acceptable\n\nThis URL can produce text/html or text/markdown.\n',
    { status: 406, headers: { 'Content-Type': 'text/plain; charset=utf-8' } }
  );
  appendVaryAccept(response.headers);
  return response;
}

/**
 * A 404 an agent can act on: the same real 404 status, with a short Markdown map of the site.
 *
 * Browsers name `text/html` explicitly and keep the styled error page; clients that send a bare
 * wildcard (curl, most agent fetch tools) or ask for Markdown get the map instead. A non-HTML 404
 * from a route handler is passed through untouched.
 */
function agentFriendly404(
  response: Response,
  siteUrl: string,
  pathname: string,
  accept: string | null
): Response {
  const isPageHtml = response.headers.get('content-type')?.includes('text/html') ?? false;
  if (!isPageHtml) return response;

  if (explicitlyAcceptsHtml(accept)) {
    appendVaryAccept(response.headers);
    return response;
  }

  return markdownResponse(notFoundMarkdown(siteUrl, pathname), 404);
}

import { beforeAll, expect, test, vi } from 'vitest';

type FetchListener = (event: { request: Request; respondWith: (r: unknown) => void }) => void;
const listeners = new Map<string, FetchListener>();

vi.mock('$app/env', () => ({ version: 'test' }));
vi.mock('$app/paths', () => ({ asset: (path: string) => `/${path}` }));
vi.mock('$app/service-worker', () => ({
  self: {
    location: { origin: 'http://localhost' },
    addEventListener: (type: string, fn: FetchListener) => listeners.set(type, fn)
  }
}));

beforeAll(async () => {
  await import('./index.ts');
});

const SONGS = '/api/mh/songs?includeDeleted=false';

function answeredByWorker(init: RequestInit, path = SONGS): boolean {
  vi.stubGlobal('fetch', async () => new Response());
  const respondWith = vi.fn();
  listeners.get('fetch')?.({ request: new Request(`http://localhost${path}`, init), respondWith });
  vi.unstubAllGlobals();
  return respondWith.mock.calls.length > 0;
}

test('sends a no-cache read of a library list itself, because WebKit skips its HTTP cache for one left alone', () => {
  expect(answeredByWorker({ cache: 'no-cache' })).toBe(true);
  expect(answeredByWorker({ cache: 'no-cache' }, '/api/mh/api/albums?merge=false')).toBe(true);
});

test('leaves every other request alone', () => {
  expect(answeredByWorker({})).toBe(false);
  expect(answeredByWorker({ cache: 'no-cache' }, '/_app/version.json')).toBe(false);
  expect(answeredByWorker({ cache: 'no-store' })).toBe(false);
  expect(answeredByWorker({ cache: 'no-cache', method: 'POST', body: 'x' })).toBe(false);
});

test('shows the offline page when a page is reloaded without a connection', async () => {
  const offlinePage = new Response('offline');
  vi.stubGlobal('fetch', async () => {
    throw new TypeError('Failed to fetch');
  });
  vi.stubGlobal('caches', { match: async () => offlinePage });
  const respondWith = vi.fn();
  // A script cannot construct a `navigate` request, so this is the shape a reload arrives in.
  const request = { method: 'GET', mode: 'navigate', cache: 'no-cache' } as Request;
  listeners.get('fetch')?.({ request, respondWith });
  await expect(respondWith.mock.calls[0]?.[0]).resolves.toBe(offlinePage);
  vi.unstubAllGlobals();
});

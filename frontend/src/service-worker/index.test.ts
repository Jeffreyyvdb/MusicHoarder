import { beforeAll, expect, test, vi } from 'vitest';

type FetchListener = (event: { request: Request; respondWith: (r: unknown) => void }) => void;
const listeners = new Map<string, FetchListener>();

vi.mock('$app/env', () => ({ version: 'test' }));
vi.mock('$app/paths', () => ({ asset: (path: string) => `/${path}` }));
vi.mock('$app/service-worker', () => ({
  self: { addEventListener: (type: string, fn: FetchListener) => listeners.set(type, fn) }
}));

beforeAll(async () => {
  await import('./index.ts');
});

function answeredByWorker(init: RequestInit): boolean {
  vi.stubGlobal('fetch', async () => new Response());
  const respondWith = vi.fn();
  listeners.get('fetch')?.({ request: new Request('http://localhost/api', init), respondWith });
  vi.unstubAllGlobals();
  return respondWith.mock.calls.length > 0;
}

test('sends a no-cache read itself, because WebKit skips its HTTP cache for one left alone', () => {
  expect(answeredByWorker({ cache: 'no-cache' })).toBe(true);
});

test('leaves every other request alone', () => {
  expect(answeredByWorker({})).toBe(false);
  expect(answeredByWorker({ cache: 'no-store' })).toBe(false);
  expect(answeredByWorker({ cache: 'no-cache', method: 'POST', body: 'x' })).toBe(false);
});

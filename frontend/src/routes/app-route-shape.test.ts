import { readdirSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const APP_ROUTES = join(import.meta.dirname, '(app)');

function serverLoads(): string[] {
  return readdirSync(APP_ROUTES, { recursive: true, encoding: 'utf8' })
    .map((path) => path.replaceAll('\\', '/'))
    .filter((path) => /(^|\/)\+(page|layout)\.server\.(ts|js)$/.test(path))
    .filter((path) => path !== '+layout.server.ts')
    .sort();
}

describe('(app) route shape', () => {
  it('has no server load besides the group root layout', () => {
    // A server load makes every tap and Back wait on __data.json plus an API round trip. The
    // root +layout.server.ts is the auth gate and reads its path untracked, so it runs once per
    // document load. (app) pages read stores (songsStore.revalidate()) instead.
    expect(
      serverLoads(),
      'A server load under (app) makes every tap and Back wait on __data.json plus an API round trip. Read a store (songsStore.revalidate()) from the page, or a universal +page.ts load, instead.'
    ).toEqual([]);
  });
});

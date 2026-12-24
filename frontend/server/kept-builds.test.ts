import { mkdir, mkdtemp, readdir, rm, writeFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { keepBuild, serveKept } from './kept-builds.ts';

const DAY = 24 * 60 * 60 * 1000;
let root: string;

beforeEach(async () => {
  root = await mkdtemp(join(tmpdir(), 'kept-builds-'));
});
afterEach(() => rm(root, { recursive: true, force: true }));

async function build(name: string, files: Record<string, string>): Promise<string> {
  for (const [file, content] of Object.entries(files)) {
    await mkdir(dirname(join(root, name, file)), { recursive: true });
    await writeFile(join(root, name, file), content);
  }
  return join(root, name, '/'); // as server/index.ts passes it
}

const kept = () => join(root, 'kept');
const keptFiles = async () => (await readdir(join(kept(), 'files', 'chunks'))).sort();

describe('kept builds', () => {
  it('keeps a replaced build for a week after it stopped being live, not after it started', async () => {
    const a = await build('a', { 'chunks/a.js': 'a', 'chunks/shared.js': 's' });
    const b = await build('b', { 'chunks/b.js': 'b', 'chunks/shared.js': 's' });
    const c = await build('c', { 'chunks/c.js': 'c' });
    const start = Date.now();

    await keepBuild(a, kept(), start);
    await keepBuild(b, kept(), start + 30 * DAY); // a was live all that time
    expect(await keptFiles()).toEqual(['a.js', 'b.js', 'shared.js']);

    await keepBuild(b, kept(), start + 36 * DAY); // a restart of the same build
    expect(await keptFiles()).toEqual(['a.js', 'b.js', 'shared.js']);

    await keepBuild(c, kept(), start + 38 * DAY);
    expect(await keptFiles()).toEqual(['b.js', 'c.js', 'shared.js']);
  });

  it('serves a kept file, compressed when asked, and nothing outside the kept files', async () => {
    const a = await build('a', { 'chunks/a.js': 'plain', 'chunks/a.js.br': 'brotli' });
    await keepBuild(a, kept());
    const serve = serveKept(kept(), '/_app/immutable/');
    const server = createServer((req, res) => {
      void serve(req, res).then((served) => served || res.writeHead(404).end());
    });
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    const get = (path: string, encoding: string) =>
      fetch(`http://127.0.0.1:${(server.address() as AddressInfo).port}/_app/immutable/${path}`, {
        headers: { 'accept-encoding': encoding },
        method: 'GET'
      });
    try {
      const plain = await get('chunks/a.js?v=1', 'identity');
      expect(await plain.text()).toBe('plain');
      expect(plain.headers.get('content-type')).toBe('text/javascript');
      expect(plain.headers.get('cache-control')).toContain('immutable');
      const head = await fetch(plain.url, { method: 'HEAD', headers: { 'accept-encoding': 'br' } });
      expect(head.headers.get('content-encoding')).toBe('br');
      expect(head.headers.get('content-length')).toBe(String('brotli'.length));
      for (const path of ['chunks/gone.js', 'chunks', '%2e%2e/live.json', '..%2flive.json']) {
        expect((await get(path, 'identity')).status).toBe(404);
      }
    } finally {
      server.close();
    }
  });
});

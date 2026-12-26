import { expect, test } from 'bun:test';
import { readFileSync } from 'node:fs';
import { inlineOffline } from '../scripts/inline-offline.mjs';

const read = (name: string) => readFileSync(new URL(`../www/${name}`, import.meta.url), 'utf8');

test('the built page carries its offline scripts and loads no file beside it', async () => {
  const html = inlineOffline(read('index.html'), read('offline.js'), read('offline-player.js'));

  expect(html).not.toContain("'./offline");
  const url = /import\('(data:[^']+)'\)/.exec(html)?.[1];
  if (!url) throw new Error('no inlined module');
  const offline = Buffer.from(url.split(',')[1] ?? '', 'base64').toString('utf8');
  expect(offline).toContain('export async function showDownloads');
  expect(offline).not.toContain("'./offline-player.js';");
  const player = /from 'data:[^,]+,([^']+)'/.exec(offline)?.[1] ?? '';
  expect(Buffer.from(player, 'base64').toString('utf8')).toBe(read('offline-player.js'));
});

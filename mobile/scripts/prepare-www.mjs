// Run by `bun run sync` before `cap sync`. Checks MH_SERVER_URL, the optional server a build opens
// on (capacitor.config.ts). Without one the app asks for an address on its first start.
//
// It also removes www/server.js, which older versions generated for the bundled page; the page
// now asks the ShellServer plugin, so a stale copy must not ship.
import { execFileSync } from 'node:child_process';
import { cpSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { inlineOffline } from './inline-offline.mjs';

const serverUrl = (process.env.MH_SERVER_URL ?? '').trim().replace(/\/+$/, '');

if (!serverUrl) {
  console.log('MH_SERVER_URL is not set: the app asks for a server address on its first start.');
} else if (!/^https:\/\//i.test(serverUrl)) {
  console.warn('MH_SERVER_URL is not https: iOS refuses plain http outside a development build.');
}

rmSync(new URL('../www/server.js', import.meta.url), { force: true });

const output = new URL('../dist/', import.meta.url);
rmSync(output, { recursive: true, force: true });
cpSync(new URL('../www/', import.meta.url), output, { recursive: true });
/** @param {string} name */
const read = (name) => readFileSync(new URL(name, output), 'utf8');
writeFileSync(
  new URL('index.html', output),
  inlineOffline(read('index.html'), read('offline.js'), read('offline-player.js'))
);

// Downloads is iOS-only. The override lets the production bundle run in a Linux browser test.
if (process.platform === 'darwin' || process.env.MH_OFFLINE_BUILD === '1') {
  const cwd = new URL('../../frontend/', import.meta.url);
  execFileSync('bun', ['install', '--frozen-lockfile'], { cwd, stdio: 'inherit' });
  execFileSync('bun', ['run', 'build'], {
    cwd,
    stdio: 'inherit',
    env: { ...process.env, MH_OFFLINE_BUILD: '1' }
  });
}

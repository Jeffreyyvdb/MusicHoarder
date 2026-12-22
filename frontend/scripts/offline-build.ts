import { copyFileSync, cpSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import type { Adapter } from '@sveltejs/kit';

// Build the same pages and lazy chunks without the server-only layout loads. A separate tree
// keeps the deployed app's session gate unconditional, including when accessed from a phone.
export function offlineBuild() {
  const root = '.offline';
  const routes = root + '/routes';
  rmSync(routes, { recursive: true, force: true });
  mkdirSync(routes, { recursive: true });
  copyFileSync('src/env.ts', root + '/env.ts');
  cpSync('src/routes/(app)', routes + '/(app)', {
    recursive: true,
    filter: (path) => !path.endsWith('.server.ts') && !path.endsWith('.test.ts')
  });
  copyFileSync('src/routes/+error.svelte', routes + '/+error.svelte');
  writeFileSync(
    routes + '/+layout.svelte',
    readFileSync('src/routes/+layout.svelte', 'utf8').replace('../app.css', '../../src/app.css')
  );
  writeFileSync(
    routes + '/(app)/+layout.ts',
    `
    import { bootOffline } from '#lib/offline-library.ts';
    export const ssr = false;
    export const load = bootOffline;
  `
  );
  const appTemplate = root + '/app.html';
  writeFileSync(
    appTemplate,
    readFileSync('src/app.html', 'utf8')
      .replaceAll(' nonce="%sveltekit.nonce%"', '')
      .replace(
        '<head>',
        `<head>
      <meta http-equiv="Content-Security-Policy" content="connect-src 'none'; img-src 'self' capacitor: data: blob:; media-src 'self' capacitor: blob:">
      <script>history.replaceState(null, '', '/overview')</script>`
      )
  );
  return {
    adapter: {
      name: 'offline-library',
      async adapt(builder) {
        const dest = '../mobile/dist';
        builder.generateEnvModule();
        builder.writeClient(dest);
        builder.writePrerendered(dest);
        await builder.generateFallback(dest + '/library.html');
      }
    } satisfies Adapter,
    files: {
      src: root,
      routes,
      appTemplate,
      serviceWorker: root + '/no-worker',
      hooks: { server: root + '/no-server' }
    },
    outDir: root + '/kit',
    version: { pollInterval: 0 },
    serviceWorker: { register: false },
    csp: {}
  };
}

// oxlint-disable node/no-top-level-await -- the process's entry point: nothing can require() it
/**
 * The production server: SvelteKit's own (`build/index.js`), plus the code of the builds before this
 * one (see `kept-builds.ts`). Without KEPT_BUILDS_DIR it is SvelteKit's server and nothing else.
 */
import { existsSync } from 'node:fs';
import type { IncomingMessage, Server, ServerResponse } from 'node:http';
import { join } from 'node:path';
import { keepBuild, serveKept } from './kept-builds.ts';

const PREFIX = '/_app/immutable/';
const client = join(import.meta.dirname, '../build/client');
const keptDir = process.env.KEPT_BUILDS_DIR;

async function start(): Promise<void> {
  if (keptDir) {
    // Before the server listens, so the files are there before any page of this build is sent. A
    // volume that is full or not writable costs the kept files, never the start.
    await keepBuild(join(client, PREFIX), keptDir).catch((error: unknown) =>
      console.error('Could not keep this build for later ones:', error)
    );
  }

  const entry = '../build/index.js';
  const { server } = (await import(entry)) as { server: Server };
  if (!keptDir) return;

  const kept = serveKept(keptDir, PREFIX);
  const listeners = server.listeners('request');
  const answer = async (req: IncomingMessage, res: ServerResponse) => {
    const path = (req.url ?? '').split('?', 1)[0];
    const missing = path.startsWith(PREFIX) && !existsSync(join(client, path));
    if (missing && (await kept(req, res))) return;
    for (const listener of listeners) listener.call(server, req, res);
  };
  server.removeAllListeners('request');
  server.on('request', (req: IncomingMessage, res: ServerResponse) => void answer(req, res));
}

await start();

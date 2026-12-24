import { createReadStream } from 'node:fs';
import {
  copyFile,
  mkdir,
  readdir,
  readFile,
  rename,
  rm,
  stat,
  utimes,
  writeFile
} from 'node:fs/promises';
import type { IncomingMessage, ServerResponse } from 'node:http';
import { dirname, extname, join, relative } from 'node:path';

/**
 * Earlier builds' JavaScript, for the pages that still run it.
 *
 * The app stays open for days, in a tab or in the iPhone app, and fetches a view's code when the view
 * is first opened. Those files carry their content's hash in their name and belong to one build, so
 * once a deploy replaced the container they were gone, and the view could only offer a refresh, which
 * stops the music. Every build now copies its files to a volume the containers share (KEPT_BUILDS_DIR),
 * and a file this build lacks is served from there.
 */

/** How long a build's files are kept after it stopped being the live one. */
const KEEP_MS = 7 * 24 * 60 * 60 * 1000;

const TYPES: Record<string, string> = {
  '.js': 'text/javascript',
  '.css': 'text/css',
  '.json': 'application/json',
  '.svg': 'image/svg+xml',
  '.png': 'image/png',
  '.webp': 'image/webp',
  '.woff2': 'font/woff2'
};

const VARIANTS = [
  { encoding: 'br', suffix: '.br' },
  { encoding: 'gzip', suffix: '.gz' }
];

async function filesUnder(dir: string): Promise<string[]> {
  const entries = await readdir(dir, { recursive: true, withFileTypes: true });
  return entries
    .filter((entry) => entry.isFile())
    .map((entry) => relative(dir, join(entry.parentPath, entry.name)));
}

/**
 * Adds this build's files (`own`) to the kept ones and drops those of builds that stopped being live
 * more than a week ago. Safe to run again, or beside a container that is doing the same: a file is
 * renamed into place whole, and the same name always means the same content.
 */
export async function keepBuild(own: string, keptDir: string, now = Date.now()): Promise<void> {
  const kept = join(keptDir, 'files');
  const liveList = join(keptDir, 'live.json');
  await mkdir(kept, { recursive: true });
  const files = await filesUnder(own);
  const present = new Set(await filesUnder(kept));

  for (const file of files) {
    if (present.has(file)) continue;
    const target = join(kept, file);
    const partial = `${target}.${process.pid}-${now}.partial`;
    await mkdir(dirname(target), { recursive: true });
    await copyFile(join(own, file), partial);
    await rename(partial, target);
  }

  // A file's time is when a build that has it was last known to be live. The build this one replaces
  // was live until now, however long ago it started, so its files are marked together with ours.
  const replaced: string[] = await readFile(liveList, 'utf8')
    .then(JSON.parse)
    .catch(() => []);
  const seen = new Date(now);
  for (const file of new Set([...replaced, ...files])) {
    await utimes(join(kept, file), seen, seen).catch(() => {});
  }
  await writeFile(`${liveList}.partial`, JSON.stringify(files));
  await rename(`${liveList}.partial`, liveList);

  for (const file of await filesUnder(kept)) {
    const path = join(kept, file);
    const info = await stat(path).catch(() => null);
    if (info && now - info.mtimeMs > KEEP_MS) await rm(path, { force: true });
  }
}

type Serve = (req: IncomingMessage, res: ServerResponse) => Promise<boolean>;

/** Answers a request for a kept file under `prefix`; resolves false when there is none. */
export function serveKept(keptDir: string, prefix: string): Serve {
  return async (req, res) => {
    const path = (req.url ?? '').split('?', 1)[0];
    if ((req.method !== 'GET' && req.method !== 'HEAD') || !path.startsWith(prefix)) return false;
    const name = path.slice(prefix.length);
    // Build output is plain names in folders. Anything else, `..` and escapes included, is not ours.
    if (!/^(?:[\w-][\w.-]*\/)*[\w-][\w.-]*$/.test(name)) return false;

    const file = join(keptDir, 'files', name);
    const plain = await stat(file).catch(() => null);
    if (!plain?.isFile()) return false;

    const accepted = String(req.headers['accept-encoding'] ?? '')
      .split(',')
      .map((part) => part.trim())
      .filter((part) => !/;\s*q=0(\.0*)?$/.test(part))
      .map((part) => part.split(';', 1)[0]);
    let source = { path: file, size: plain.size, encoding: '' };
    for (const { encoding, suffix } of VARIANTS) {
      if (!accepted.includes(encoding)) continue;
      const variant = await stat(file + suffix).catch(() => null);
      if (!variant) continue;
      source = { path: file + suffix, size: variant.size, encoding };
      break;
    }

    res.writeHead(200, {
      'content-type': TYPES[extname(name)] ?? 'application/octet-stream',
      'content-length': source.size,
      'cache-control': 'public,max-age=31536000,immutable',
      'x-content-type-options': 'nosniff',
      vary: 'Accept-Encoding',
      ...(source.encoding ? { 'content-encoding': source.encoding } : {})
    });
    if (req.method === 'HEAD') {
      res.end();
      return true;
    }
    createReadStream(source.path)
      .on('error', () => res.destroy())
      .pipe(res);
    return true;
  };
}

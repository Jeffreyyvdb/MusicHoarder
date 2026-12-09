import { existsSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it, vi } from 'vitest';
import { load } from './+layout.server';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');

const STATIC_IMPORT_RE =
  /(?:^|[\n;])\s*(?:import|export)\s+(?!type\b)(?:[^'"]*?\s+from\s+)?['"]([^'"]+)['"]/g;

function extractScriptText(filePath: string, source: string): string {
  if (!filePath.endsWith('.svelte')) return source;
  const { instance, module } = parse(source, { modern: true });
  const scripts: string[] = [];
  for (const block of [module, instance]) {
    if (!block) continue;
    const { start, end } = block.content as { start?: number; end?: number };
    if (typeof start === 'number' && typeof end === 'number') {
      scripts.push(source.slice(start, end));
    }
  }
  return scripts.join('\n');
}

function stripComments(code: string): string {
  return code.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|[^:\\])\/\/[^\n]*/g, '$1');
}

function resolveImport(fromFile: string, specifier: string): string | null {
  let candidate: string;
  if (specifier.startsWith('#lib/')) {
    candidate = resolve(SRC_ROOT, 'lib', specifier.slice('#lib/'.length));
  } else if (specifier.startsWith('$lib/')) {
    candidate = resolve(SRC_ROOT, 'lib', specifier.slice('$lib/'.length));
  } else if (specifier.startsWith('.')) {
    candidate = resolve(dirname(fromFile), specifier);
  } else {
    return null;
  }

  const attempts = [
    candidate,
    `${candidate}.ts`,
    `${candidate}.js`,
    `${candidate}.svelte`,
    resolve(candidate, 'index.ts'),
    resolve(candidate, 'index.js')
  ];
  for (const path of attempts) {
    if (existsSync(path)) return path;
  }
  return null;
}

function collectStaticGraph(entry: string): Map<string, string[]> {
  const chains = new Map<string, string[]>();
  const queue: Array<{ file: string; chain: string[] }> = [
    { file: entry, chain: [relative(FRONTEND_ROOT, entry)] }
  ];

  while (queue.length > 0) {
    const current = queue.shift()!;
    const rel = relative(FRONTEND_ROOT, current.file);
    if (chains.has(rel)) continue;
    chains.set(rel, current.chain);

    const source = readFileSync(current.file, 'utf8');
    const code = stripComments(extractScriptText(current.file, source));
    for (const match of code.matchAll(STATIC_IMPORT_RE)) {
      const target = resolveImport(current.file, match[1]);
      if (!target) continue;
      const targetRel = relative(FRONTEND_ROOT, target);
      if (!chains.has(targetRel)) {
        queue.push({ file: target, chain: [...current.chain, targetRel] });
      }
    }
  }

  return chains;
}

function makeEvent(routeId: string | null, fetchMock: typeof fetch) {
  let insideUntrack = false;
  let routeIdReadUntracked = false;
  let routeIdReadTracked = false;

  const untrack = vi.fn(<T>(fn: () => T): T => {
    insideUntrack = true;
    try {
      return fn();
    } finally {
      insideUntrack = false;
    }
  });

  const route = {
    get id() {
      if (insideUntrack) {
        routeIdReadUntracked = true;
      } else {
        routeIdReadTracked = true;
      }
      return routeId;
    }
  };

  return {
    event: {
      fetch: fetchMock,
      route,
      untrack
    } as unknown as Parameters<typeof load>[0],
    untrack,
    get routeIdReadUntracked() {
      return routeIdReadUntracked;
    },
    get routeIdReadTracked() {
      return routeIdReadTracked;
    }
  };
}

describe('root +layout.server.ts load', () => {
  it('returns null without fetching /api/version for /(app) routes', async () => {
    const fetchMock = vi.fn(async () => Response.json({ version: '1.2.3' }));
    const ctx = makeEvent('/(app)/library', fetchMock as unknown as typeof fetch);

    const result = await load(ctx.event);

    expect(result).toEqual({ appVersion: null });
    expect(fetchMock).not.toHaveBeenCalled();
    expect(ctx.untrack).toHaveBeenCalledTimes(1);
    expect(ctx.routeIdReadUntracked).toBe(true);
    expect(ctx.routeIdReadTracked).toBe(false);
  });

  it('fetches /api/version during SSR for public routes and reads route.id untracked', async () => {
    const fetchMock = vi.fn(async () => Response.json({ version: '2.4.0' }));
    const ctx = makeEvent('/', fetchMock as unknown as typeof fetch);

    const result = await load(ctx.event);

    expect(result).toEqual({ appVersion: '2.4.0' });
    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(ctx.untrack).toHaveBeenCalledTimes(1);
    expect(ctx.routeIdReadUntracked).toBe(true);
    expect(ctx.routeIdReadTracked).toBe(false);
  });

  it('falls back to null during SSR when getVersion fails or times out', async () => {
    const fetchMock = vi.fn(async () => {
      throw new DOMException('Timed out', 'TimeoutError');
    });
    const ctx = makeEvent('/shared', fetchMock as unknown as typeof fetch);

    const result = await load(ctx.event);

    expect(result).toEqual({ appVersion: null });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it('handles null route.id gracefully during SSR', async () => {
    const fetchMock = vi.fn(async () => Response.json({ version: '2.4.0' }));
    const ctx = makeEvent(null, fetchMock as unknown as typeof fetch);

    const result = await load(ctx.event);

    expect(result).toEqual({ appVersion: '2.4.0' });
    expect(fetchMock).toHaveBeenCalledTimes(1);
  });
});

describe('root layout client bundle boundaries', () => {
  it('keeps src/lib/api-client.ts out of +layout.svelte and any client root layout module', () => {
    const clientEntries = [
      resolve(SRC_ROOT, 'routes/+layout.svelte'),
      resolve(SRC_ROOT, 'routes/+layout.ts'),
      resolve(SRC_ROOT, 'routes/+layout.js')
    ].filter((entry) => existsSync(entry));

    expect(clientEntries).toContain(resolve(SRC_ROOT, 'routes/+layout.svelte'));

    const violations = clientEntries.flatMap((entry) => {
      const graph = collectStaticGraph(entry);
      const chain = graph.get('src/lib/api-client.ts');
      return chain ? [`src/lib/api-client.ts <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });
});

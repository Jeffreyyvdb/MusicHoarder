import { existsSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it, vi } from 'vitest';
import { load } from './+layout.server';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');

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
});

describe('root layout client bundle boundaries', () => {
  it('keeps api-client, nav.ts, and svelte-sonner out of +layout.svelte and any client root layout module', () => {
    const clientEntries = [
      resolve(SRC_ROOT, 'routes/+layout.svelte'),
      resolve(SRC_ROOT, 'routes/+layout.ts'),
      resolve(SRC_ROOT, 'routes/+layout.js')
    ].filter((entry) => existsSync(entry));

    expect(clientEntries).toContain(resolve(SRC_ROOT, 'routes/+layout.svelte'));

    const forbiddenFiles = [
      'src/lib/api-client.ts',
      'src/lib/nav.ts',
      'src/lib/components/ui/sonner/index.ts',
      'src/lib/components/ui/sonner/sonner.svelte'
    ];
    const forbiddenPackages = ['svelte-sonner'];

    const violations = clientEntries.flatMap((entry) => {
      const { files, packages } = collectStaticGraph(entry);
      const fileHits = forbiddenFiles.flatMap((mod) => {
        const chain = files.get(mod);
        return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
      });
      const pkgHits = [...packages.entries()].flatMap(([pkg, chain]) =>
        forbiddenPackages.some((banned) => pkg === banned || pkg.startsWith(`${banned}/`))
          ? [`${pkg} <- ${chain.join(' -> ')}`]
          : []
      );
      return [...fileHits, ...pkgHits];
    });

    expect(violations).toEqual([]);
  });

  it.each([
    'routes/login/+page.svelte',
    'routes/invite/[token]/+page.svelte',
    'routes/+error.svelte'
  ])('keeps src/lib/utils.ts and tailwind-merge out of %s', (entryRel) => {
    const entry = resolve(SRC_ROOT, entryRel);
    const { files, packages } = collectStaticGraph(entry);

    const forbiddenFiles = [
      'src/lib/utils.ts',
      'src/lib/components/ui/button/index.ts',
      'src/lib/components/ui/button/button.svelte',
      'src/lib/components/ui/input/index.ts',
      'src/lib/components/ui/input/input.svelte'
    ];
    const forbiddenPackages = ['tailwind-merge', 'tailwind-variants'];

    const fileHits = forbiddenFiles.flatMap((mod) => {
      const chain = files.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });
    const pkgHits = [...packages.entries()].flatMap(([pkg, chain]) =>
      forbiddenPackages.some((banned) => pkg === banned || pkg.startsWith(`${banned}/`))
        ? [`${pkg} <- ${chain.join(' -> ')}`]
        : []
    );

    expect([...fileHits, ...pkgHits]).toEqual([]);
  });
});

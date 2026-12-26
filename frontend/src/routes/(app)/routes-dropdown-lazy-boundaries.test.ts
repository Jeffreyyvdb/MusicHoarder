import { readdirSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const APP_ROUTES_ROOT = resolve(SRC_ROOT, 'routes/(app)');
const FORBIDDEN_MODULE = 'src/lib/components/ui/dropdown-menu/index.ts';

function collectRouteEntries(dir: string, out: string[] = []): string[] {
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const fullPath = resolve(dir, entry.name);
    if (entry.isDirectory()) {
      collectRouteEntries(fullPath, out);
    } else if (entry.name === '+page.svelte' || entry.name === '+layout.svelte') {
      out.push(fullPath);
    }
  }
  return out;
}

describe('(app) route dropdown-menu lazy boundaries', () => {
  it('keeps dropdown-menu/index.ts out of the static import graph of every (app) route', () => {
    const routeEntries = collectRouteEntries(APP_ROUTES_ROOT).sort();
    expect(routeEntries.length).toBeGreaterThan(20);

    const violations: string[] = [];
    for (const entry of routeEntries) {
      const graph = collectStaticGraph(entry).files;
      const chain = graph.get(FORBIDDEN_MODULE);
      if (chain) {
        violations.push(`${relative(FRONTEND_ROOT, entry)}: ${chain.join(' -> ')}`);
      }
    }

    expect(violations).toEqual([]);
  });
});

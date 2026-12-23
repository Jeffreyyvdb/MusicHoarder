import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const APP_ROUTES_ROOT = resolve(SRC_ROOT, 'routes/(app)');
const FORBIDDEN_MODULE = 'src/lib/components/ui/dropdown-menu/index.ts';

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
    ...(candidate.endsWith('.js') ? [`${candidate.slice(0, -3)}.ts`] : []),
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

const resolvedImportsCache = new Map<string, string[]>();

function getStaticImports(file: string): string[] {
  const cached = resolvedImportsCache.get(file);
  if (cached) return cached;

  const source = readFileSync(file, 'utf8');
  const code = stripComments(extractScriptText(file, source));
  const targets: string[] = [];
  for (const match of code.matchAll(STATIC_IMPORT_RE)) {
    const target = resolveImport(file, match[1]);
    if (target) targets.push(target);
  }
  resolvedImportsCache.set(file, targets);
  return targets;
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

    for (const target of getStaticImports(current.file)) {
      const targetRel = relative(FRONTEND_ROOT, target);
      if (!chains.has(targetRel)) {
        queue.push({ file: target, chain: [...current.chain, targetRel] });
      }
    }
  }

  return chains;
}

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
      const graph = collectStaticGraph(entry);
      const chain = graph.get(FORBIDDEN_MODULE);
      if (chain) {
        violations.push(`${relative(FRONTEND_ROOT, entry)}: ${chain.join(' -> ')}`);
      }
    }

    expect(violations).toEqual([]);
  });
});

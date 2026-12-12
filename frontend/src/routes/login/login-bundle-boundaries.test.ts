import { existsSync, readFileSync, statSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');
const LOGIN_ENTRY = resolve(SRC_ROOT, 'routes/login/+page.svelte');

/**
 * Modules that must stay out of `/login`'s static import graph so signed-out visitors only
 * download the login UI and minimal auth helpers before hydration.
 */
const FORBIDDEN_STATIC_MODULES = ['src/lib/api-client.ts'];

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
    if (existsSync(path) && statSync(path).isFile()) return path;
  }
  return null;
}

/**
 * Walks every static import reachable from `entry` and returns a map of
 * `relativePath -> importChain` so a failing assertion pinpoints the exact static edge.
 */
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

describe('/login bundle boundaries', () => {
  it('excludes api-client.ts from the static route graph', () => {
    const graph = collectStaticGraph(LOGIN_ENTRY);
    // Sanity check: the traversal should reach the standalone auth helpers and WebAuthn client.
    expect(graph.has('src/lib/auth/login-client.ts')).toBe(true);
    expect(graph.has('src/lib/auth/demo-login.ts')).toBe(true);
    expect(graph.has('src/lib/webauthn-client.ts')).toBe(true);

    const violations = FORBIDDEN_STATIC_MODULES.flatMap((mod) => {
      const chain = graph.get(mod);
      return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
    });

    expect(violations).toEqual([]);
  });
});

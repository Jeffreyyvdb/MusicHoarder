// The static import graph behind the boundary tests: what a route pulls in before any `import()`.
import { existsSync, readFileSync, statSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../..');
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
  } else if (specifier.startsWith('.')) {
    candidate = resolve(dirname(fromFile), specifier);
  } else {
    return null;
  }

  const attempts = [
    candidate,
    candidate.replace(/\.js$/, '.ts'),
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

const importCache = new Map<string, string[]>();

function staticImports(file: string): string[] {
  let specifiers = importCache.get(file);
  if (!specifiers) {
    const source = readFileSync(file, 'utf8');
    const code = stripComments(extractScriptText(file, source));
    specifiers = Array.from(code.matchAll(STATIC_IMPORT_RE), (match) => match[1]);
    importCache.set(file, specifiers);
  }
  return specifiers;
}

/**
 * Walks every static import reachable from `entry`. Both maps go from what was reached (a path
 * relative to `frontend/`, or a package specifier) to the import chain that reached it, so a
 * failing assertion pinpoints the exact static edge.
 */
export function collectStaticGraph(entry: string): {
  files: Map<string, string[]>;
  packages: Map<string, string[]>;
} {
  const files = new Map<string, string[]>();
  const packages = new Map<string, string[]>();
  const queue: Array<{ file: string; chain: string[] }> = [
    { file: entry, chain: [relative(FRONTEND_ROOT, entry)] }
  ];

  while (queue.length > 0) {
    const current = queue.shift()!;
    const rel = relative(FRONTEND_ROOT, current.file);
    if (files.has(rel)) continue;
    files.set(rel, current.chain);

    for (const specifier of staticImports(current.file)) {
      const target = resolveImport(current.file, specifier);
      if (!target) {
        if (!packages.has(specifier)) {
          packages.set(specifier, [...current.chain, specifier]);
        }
        continue;
      }
      const targetRel = relative(FRONTEND_ROOT, target);
      if (!files.has(targetRel)) {
        queue.push({ file: target, chain: [...current.chain, targetRel] });
      }
    }
  }

  return { files, packages };
}

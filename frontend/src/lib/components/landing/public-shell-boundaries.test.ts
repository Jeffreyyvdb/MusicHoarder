import { existsSync, readFileSync } from 'node:fs';
import { dirname, relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');

const PUBLIC_ENTRIES = [
  resolve(SRC_ROOT, 'lib/components/landing/PublicPageShell.svelte'),
  resolve(SRC_ROOT, 'routes/+page.svelte'),
  resolve(SRC_ROOT, 'lib/components/landing/ProsePageView.svelte')
];

// Lucide's component is slow to hydrate: public-icons.svelte has its icons as plain markup.
// liquid-glass-svelte is the Glass theme's WebGL engine: the theme is switched on inside the app, so
// the public pages never draw it and must not ship it.
const FORBIDDEN_PACKAGES = [
  '@lucide/svelte',
  'bits-ui',
  'tailwind-merge',
  'tailwind-variants',
  'liquid-glass-svelte'
];

const FORBIDDEN_INTERNAL_MODULES = [
  'src/lib/utils.ts',
  'src/lib/components/ui/button/index.ts',
  'src/lib/components/ui/button/button.svelte',
  'src/lib/components/ui/dropdown-menu/index.ts',
  'src/lib/api-client.ts'
];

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

function resolveInternalImport(fromFile: string, specifier: string): string | null {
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

/**
 * Walks every static import reachable from `entry` and returns both resolved internal files and
 * bare package specifiers mapped to their import chain.
 */
function collectStaticGraph(entry: string): {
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

    const source = readFileSync(current.file, 'utf8');
    const code = stripComments(extractScriptText(current.file, source));
    for (const match of code.matchAll(STATIC_IMPORT_RE)) {
      const specifier = match[1];
      const target = resolveInternalImport(current.file, specifier);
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

describe('public shell static import boundaries', () => {
  it.each(PUBLIC_ENTRIES)(
    '%s excludes @lucide/svelte, bits-ui, tailwind-merge, tailwind-variants, #lib/utils, ui/button, and api-client',
    (entry) => {
      const { files, packages } = collectStaticGraph(entry);
      // Sanity check: every public entry reaches LandingNav and ThemeToggle.
      expect(files.has('src/lib/components/landing/LandingNav.svelte')).toBe(true);
      expect(files.has('src/lib/components/ThemeToggle.svelte')).toBe(true);

      const packageViolations: string[] = [];
      for (const [pkg, chain] of packages) {
        if (FORBIDDEN_PACKAGES.some((banned) => pkg === banned || pkg.startsWith(`${banned}/`))) {
          packageViolations.push(`${pkg} <- ${chain.join(' -> ')}`);
        }
      }

      const fileViolations = FORBIDDEN_INTERNAL_MODULES.flatMap((mod) => {
        const chain = files.get(mod);
        return chain ? [`${mod} <- ${chain.join(' -> ')}`] : [];
      });

      expect([...packageViolations, ...fileViolations]).toEqual([]);
    }
  );

  // Every page loads the root layout and the root error page up front (SvelteKit loads the error
  // page with the first route), the public ones included, so nothing they import statically may
  // pull in the Glass theme's engine: the theme's own code loads once it is switched on.
  it.each([resolve(SRC_ROOT, 'routes/+layout.svelte'), resolve(SRC_ROOT, 'routes/+error.svelte')])(
    '%s excludes liquid-glass-svelte',
    (entry) => {
      const { packages } = collectStaticGraph(entry);
      const glass = [...packages]
        .filter(([pkg]) => pkg === 'liquid-glass-svelte' || pkg.startsWith('liquid-glass-svelte/'))
        .map(([pkg, chain]) => `${pkg} <- ${chain.join(' -> ')}`);
      expect(glass).toEqual([]);
    }
  );
});

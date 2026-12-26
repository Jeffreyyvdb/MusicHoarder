import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { collectStaticGraph } from '#lib/testing/static-graph.ts';

const FRONTEND_ROOT = resolve(import.meta.dirname, '../../../..');
const SRC_ROOT = resolve(FRONTEND_ROOT, 'src');

const PUBLIC_ENTRIES = [
  resolve(SRC_ROOT, 'lib/components/landing/PublicPageShell.svelte'),
  resolve(SRC_ROOT, 'routes/+page.svelte'),
  resolve(SRC_ROOT, 'lib/components/landing/ProsePageView.svelte')
];

// Lucide's component is slow to hydrate: public-icons.svelte has its icons as plain markup.
// liquid-glass-svelte is the Glass theme's WebGL engine: the theme is switched on inside the app, so
// the public pages never draw it and must not ship it (glass-imports.test.ts holds the whole app to
// loading it lazily; this holds these entries to not reaching it at all).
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
});

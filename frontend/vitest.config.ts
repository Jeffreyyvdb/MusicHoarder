import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { configDefaults, defineConfig } from 'vitest/config';

// Standalone config for server-side unit tests. We deliberately do NOT load the SvelteKit/Tailwind
// plugin chain here: the units under test (e.g. src/lib/server/*) are plain Node modules, so a bare
// node environment keeps the suite fast and free of browser/SSR machinery. `#lib` resolves through
// package.json `imports`, so pure-logic modules under it (e.g. api-client's album grouping) import
// without an alias; the only browser-touching helper they pull in (webauthn-client) gates every DOM
// access behind `typeof`. This also preserves scripts/ci-checks.sh's single-writer invariant for
// .svelte-kit/: without the SvelteKit plugin here, vitest never reads or writes .svelte-kit/.
//
// The one plugin we do load is vite-plugin-svelte, purely as a *resolver*: `#lib/nav.ts` holds the
// nav's icon components alongside its routes and matchers (one source of truth for both), so
// importing it drags in `@lucide/svelte`'s `.svelte` files. Node can't load those unaided. No test
// renders a component — this just lets the import succeed.
//
// The exhaustive invariant checkers (*.invariants.test.ts) take longer than the frontend CI job's
// budget allows, so they run on their own: `bun run test:invariants`, and the `invariants` CI job.
const invariants = process.env.MH_INVARIANTS === '1';
const ci = Boolean(process.env.CI && process.env.CI !== 'false' && process.env.CI !== '0');

const SONGS_CLIENT_RE =
  /\/(?:songs|library-feed|playlists|dedup-queue|inbox-queue-loader|queue-count|async-resource|quality-detail-loader|tag-review-detail-loader|pipeline-controls|overview-shelves|viewport-fill|search-status-announcer|catalog-page|downloads|downloads-library-reactivity|offline|offline-sync|artist-portraits\.client)(?:\.svelte(?:\.(?:bench\.)?test)?|\.toggle-like\.bench\.test)\.ts$/;
const ARTIST_PORTRAITS_TEST_RE = /\/artist-portraits\.svelte\.test\.ts$/;
const ARTIST_PORTRAITS_REAL = join(
  import.meta.dirname,
  'src/lib/library/artist-portraits.svelte.ts'
);
const ARTIST_PORTRAITS_CLIENT_VIRTUAL = join(
  import.meta.dirname,
  'src/lib/library/artist-portraits.client.svelte.ts'
);
const SVELTE_CLIENT_ENTRY = join(import.meta.dirname, 'node_modules/svelte/src/index-client.js');
const SVELTE_REACTIVITY_CLIENT_ENTRY = join(
  import.meta.dirname,
  'node_modules/svelte/src/reactivity/index-client.js'
);

export default defineConfig({
  plugins: [
    {
      name: 'songs-svelte-client',
      enforce: 'pre',
      resolveId(source, importer) {
        if (
          source === ARTIST_PORTRAITS_CLIENT_VIRTUAL ||
          source.endsWith('/artist-portraits.client.svelte.ts')
        ) {
          return ARTIST_PORTRAITS_CLIENT_VIRTUAL;
        }
        if (importer && ARTIST_PORTRAITS_TEST_RE.test(importer)) {
          if (source === './artist-portraits.svelte.ts') return ARTIST_PORTRAITS_CLIENT_VIRTUAL;
          if (source === 'svelte') return SVELTE_CLIENT_ENTRY;
          if (source === 'svelte/reactivity') return SVELTE_REACTIVITY_CLIENT_ENTRY;
        }
        if (importer && SONGS_CLIENT_RE.test(importer)) {
          if (source === 'svelte') return SVELTE_CLIENT_ENTRY;
          if (source === 'svelte/reactivity') return SVELTE_REACTIVITY_CLIENT_ENTRY;
        }
        return null;
      },
      load(id) {
        if (id === ARTIST_PORTRAITS_CLIENT_VIRTUAL) {
          return readFileSync(ARTIST_PORTRAITS_REAL, 'utf8');
        }
        return null;
      }
    },
    svelte({
      dynamicCompileOptions: ({ filename }) =>
        SONGS_CLIENT_RE.test(filename) || ARTIST_PORTRAITS_TEST_RE.test(filename)
          ? { generate: 'client' }
          : undefined
    })
  ],
  test: {
    environment: 'node',
    include: invariants
      ? ['src/**/*.invariants.test.ts']
      : [
          'src/**/*.{test,spec}.ts',
          'server/**/*.test.ts',
          'oxlint/**/*.test.ts',
          'release-notes/**/*.test.ts',
          'scripts/**/*.test.ts'
        ],
    exclude: invariants
      ? configDefaults.exclude
      : [...configDefaults.exclude, '**/*.invariants.test.ts'],
    // Files share a worker's module cache instead of each loading the app again, which
    // src/test-setup.ts makes safe by resetting modules and stubs around every file. Files and
    // the tests in them run in a random order, so a test that leans on another's leftovers
    // fails early; the seed is printed, and `--sequence.seed=<n>` replays an order.
    isolate: false,
    setupFiles: ['src/test-setup.ts'],
    sequence: { shuffle: true },
    // On 4-core CI runners, cap worker forks at 3 so the main Vite transform server keeps a core
    // without oversubscription, and add timeout headroom for runner CPU variance while keeping
    // local defaults fast (5000ms, unbounded workers).
    ...(ci ? { maxWorkers: 3, testTimeout: 10_000 } : {})
  }
});

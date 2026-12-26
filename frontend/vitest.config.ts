import { readFileSync } from 'node:fs';
import { availableParallelism, totalmem } from 'node:os';
import { join } from 'node:path';
import { svelte } from '@sveltejs/vite-plugin-svelte';
import { configDefaults, defineConfig } from 'vitest/config';

// Standalone config for unit tests. We deliberately do NOT load the SvelteKit/Tailwind plugin
// chain here, to stay fast and keep the .svelte-kit single-writer rule of scripts/ci-checks.sh.
// Components render through svelte/server. Files matching SONGS_CLIENT_RE compile for the client.
//
// The exhaustive invariant checkers (*.invariants.test.ts) take longer than the frontend CI job's
// budget allows, so they run on their own: `bun run test:invariants`, and the `invariants` CI job.
const invariants = process.env.MH_INVARIANTS === '1';
const ci = Boolean(process.env.CI && process.env.CI !== 'false' && process.env.CI !== '0');

// Each worker can take around 600 MB, so locally allow one per 4 GB of RAM: on a laptop with many
// cores and little memory, a worker per core gets processes OOM-killed. Rounded, because the OS
// reports less than the installed RAM. Never more than Vitest's own default, which is all cores
// but one for `vitest run` and half of them in watch mode.
const cores = availableParallelism();
const vitestDefaultWorkers = process.argv.includes('run') ? cores - 1 : Math.floor(cores / 2);
const localMaxWorkers = Math.max(
  1,
  Math.min(vitestDefaultWorkers, Math.round(totalmem() / 4 / 1024 ** 3))
);

const SONGS_CLIENT_RE =
  /\/(?:songs|library-feed|playlists|dedup-queue|inbox-queue-loader|queue-count|async-resource|quality-detail-loader|pipeline-controls|overview-shelves|viewport-fill|search-status-announcer|pairing-countdown|catalog-page|downloads|offline|offline-sync|track-list-view|artist-portraits\.client)(?:\.svelte(?:\.(?:bench\.)?test)?)\.ts$/;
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
    // without oversubscription, and add timeout headroom for runner CPU variance. Local runs keep
    // the default 5000ms timeout and size their workers to the machine.
    ...(ci ? { maxWorkers: 3, testTimeout: 10_000 } : { maxWorkers: localMaxWorkers })
  }
});

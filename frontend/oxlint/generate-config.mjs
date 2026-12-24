// Writes .oxlintrc.json: every oxlint rule of CATEGORIES in PLUGINS is on, except the rules in
// OFF (with their reason) and the rules the current tree breaks. Those go off for the narrowest
// file kind (tests, components, other code) that holds all their findings, with their count
// beside them, so a rule that reaches zero findings turns itself back on. Rerun after an oxlint
// upgrade or a cleanup:
//   bun oxlint/generate-config.mjs
import { execFileSync } from 'node:child_process';
import { rmSync, writeFileSync } from 'node:fs';
import { OPACITY_EXEMPT_FILE, TAILWIND_V3_EXEMPT_PREFIX } from './local.mjs';

const OUTPUT = '.oxlintrc.json';
const OXLINT = 'node_modules/.bin/oxlint';
const CATEGORIES = ['correctness', 'suspicious', 'perf', 'pedantic', 'style', 'restriction'];
const PLUGINS = ['eslint', 'typescript', 'unicorn', 'oxc', 'import', 'promise', 'node', 'jsdoc'];

/** The rules of CATEGORIES, as `plugin/rule`, type-aware ones (oxlint-tsgolint) included. */
const RULES = JSON.parse(
  execFileSync(OXLINT, ['--rules', '--format', 'json'], { encoding: 'utf8' })
)
  .filter((rule) => CATEGORIES.includes(rule.category))
  .map((rule) => ({ ...rule, id: `${rule.scope}/${rule.value}` }));

/**
 * File kinds, most specific first; a file belongs to the first kind it matches. oxlint's
 * categories do not reach a plugin that only an override turns on, so a kind's own plugins get
 * their rules listed one by one.
 */
const KINDS = [
  {
    name: 'tests',
    files: ['**/*.test.ts'],
    plugins: ['vitest'],
    match: (f) => f.endsWith('.test.ts')
  },
  { name: 'components', files: ['**/*.svelte'], match: (f) => f.endsWith('.svelte') },
  {
    name: 'other',
    files: ['**/*'],
    excludeFiles: ['**/*.test.ts', '**/*.svelte'],
    match: () => true
  }
];

/** Rules that stay off whatever the tree holds. */
const OFF = {
  'eslint/curly': 'the formatter owns this (eslint-config-prettier turned it off)',
  'unicorn/empty-brace-spaces': 'the formatter owns this (eslint-config-prettier turned it off)',
  'unicorn/no-nested-ternary': 'the formatter owns this (eslint-config-prettier turned it off)',
  'unicorn/number-literal-case': 'the formatter owns this (eslint-config-prettier turned it off)',
  'typescript/no-unsafe-class-instance-assignment':
    'oxlint 1.96 lists it but oxlint-tsgolint 7.0.2009 does not implement it, so type-aware linting aborts with "unknown rule"; drop this line once a tsgolint release ships it'
};

/** Options for rules that are on. */
const OPTIONS = {
  'eslint/no-unused-vars': [{ argsIgnorePattern: '^_', varsIgnorePattern: '^_' }],
  // Vitest's expect takes a message as its second argument.
  'vitest/valid-expect': [{ maxArgs: 2 }]
};
const on = (rule) => (OPTIONS[rule] ? ['error', ...OPTIONS[rule]] : 'error');
const pluginOf = (rule) => rule.split('/')[0];

const SOURCES = ['src/**/*.ts', 'src/**/*.svelte'];
const TESTS = ['src/**/*.test.ts'];

// The skins' switches: only the places that turn a skin on or off read them. Everything else asks
// for a look (skinLook, glassSurface), so a skin can never change what a component renders.
const SKIN_PATTERNS = [
  { group: ['**/hardware-mode.svelte*'], importNames: ['hardwareMode'] },
  { group: ['**/hardware/behaviors/active*'], importNames: ['skinActive'] },
  { group: ['**/glass/glass-mode.svelte*'], importNames: ['glassMode', 'glassActive'] }
];
const SKIN_EXEMPT = [
  'src/lib/hardware/**',
  'src/lib/glass/**',
  'src/routes/+layout.svelte',
  'src/lib/components/v2/AccountPanel.svelte',
  'src/lib/components/CommandPalette.svelte'
];
const FLY_PATH = {
  name: 'svelte/transition',
  importNames: ['fly'],
  message:
    "Import `fly` from #lib/motion, not svelte/transition: Reduce Motion's CSS clamp cannot reach Svelte's Web Animations, and that `fly` applies motionFly to its parameters."
};
const FLY_HOME = 'src/lib/motion.ts';
const CAPACITOR_PATTERN = {
  group: ['@capacitor/*'],
  message:
    'The web bundle never imports @capacitor/*: the app shell injects its bridge, reached through #lib/native/shell, and the same pages run in a plain browser.'
};
const TV_PATH = {
  name: 'tailwind-variants',
  message:
    'Import from tailwind-variants/lite: the main entry bundles its own copy of tailwind-merge, which #lib/utils already ships configured.'
};
const API_CLIENT_PATTERN = {
  group: ['#lib/api-client', '#lib/api-client.*', '**/api-client', '**/api-client.*'],
  message:
    'The app shell and the main listening pages must not import #lib/api-client: import from #lib/api/<domain>.ts or #lib/media-urls.ts instead so unused endpoints stay out of what they load first.'
};
const API_CLIENT_SHELL_FILES = [
  'src/routes/(app)/+layout.svelte',
  'src/lib/components/v2/AppShellV2.svelte',
  'src/lib/browse-filter.ts',
  'src/lib/components/file-browser/TrackList.svelte',
  'src/lib/components/v2/LibraryAlbumsGridV2.svelte',
  'src/lib/components/v2/LibraryAlbumsMenuV2.svelte',
  'src/lib/components/v2/LibraryAlbumsViewV2.svelte',
  'src/lib/components/v2/LibraryOverviewV2.svelte',
  'src/lib/components/v2/LibraryTracksViewV2.svelte',
  'src/lib/components/v2/PlaylistCover.svelte',
  'src/lib/components/v2/PlaylistDetailV2.svelte',
  'src/lib/components/v2/AddTracksSheet.svelte',
  'src/lib/components/v2/TrackRowMenu.svelte',
  'src/lib/components/v2/TrackRowText.svelte',
  'src/lib/download-auth-recovery.ts',
  'src/lib/library-feed.ts',
  'src/lib/library-playback.ts',
  'src/lib/library/artist-portraits.svelte.ts',
  'src/lib/library/library-route.svelte.ts',
  'src/lib/library/overview-shelves.ts',
  'src/lib/queue/queue-actions.ts',
  'src/lib/components/library-offline-poll.svelte.ts',
  'src/lib/components/version-update-controller.svelte.ts',
  'src/lib/library/last-played.ts',
  'src/lib/native/push.ts',
  'src/lib/native/widgets.ts',
  'src/lib/push/web-push.ts',
  'src/lib/stores/app-version.svelte.ts',
  'src/lib/stores/chat.svelte.ts',
  'src/lib/stores/downloads.svelte.ts',
  'src/lib/stores/nav-badges.svelte.ts',
  'src/lib/stores/pipeline-overlay.svelte.ts',
  'src/lib/stores/playback-sync.svelte.ts',
  'src/lib/stores/playlists.svelte.ts',
  'src/lib/stores/quality-progress.svelte.ts',
  'src/lib/stores/send-to.svelte.ts',
  'src/lib/stores/share-sheet.svelte.ts',
  'src/lib/stores/songs.svelte.ts',
  'src/lib/stores/storage-usage.svelte.ts',
  'src/lib/track-list-view.svelte.ts'
];

/** no-restricted-imports takes one option set per file, so each exemption gets its own override. */
function restrictedImportOverrides() {
  const rule = (options) => ({ rules: { 'eslint/no-restricted-imports': ['error', options] } });
  return [
    {
      files: SOURCES,
      excludeFiles: [...SKIN_EXEMPT, FLY_HOME, ...API_CLIENT_SHELL_FILES],
      ...rule({ patterns: [...SKIN_PATTERNS, CAPACITOR_PATTERN], paths: [FLY_PATH, TV_PATH] })
    },
    {
      files: API_CLIENT_SHELL_FILES,
      ...rule({
        patterns: [...SKIN_PATTERNS, CAPACITOR_PATTERN, API_CLIENT_PATTERN],
        paths: [FLY_PATH, TV_PATH]
      })
    },
    {
      files: SKIN_EXEMPT,
      ...rule({ patterns: [CAPACITOR_PATTERN], paths: [FLY_PATH, TV_PATH] })
    },
    { files: [FLY_HOME], ...rule({ patterns: [...SKIN_PATTERNS, CAPACITOR_PATTERN] }) }
  ];
}

/** `off` maps a scope ('root' or a kind's name) to { rule: note }. */
function buildConfig(off) {
  const offRules = (scope) =>
    Object.fromEntries(Object.keys(off[scope] ?? {}).map((r) => [r, 'off']));
  return {
    $schema: './node_modules/oxlint/configuration_schema.json',
    plugins: PLUGINS,
    jsPlugins: ['./oxlint/local.mjs'],
    categories: Object.fromEntries(CATEGORIES.map((category) => [category, 'error'])),
    env: { builtin: true, browser: true, node: true },
    ignorePatterns: ['build/', '.svelte-kit/', 'dist/', 'node_modules/'],
    options: { typeAware: true, reportUnusedDisableDirectives: 'error' },
    rules: {
      ...Object.fromEntries(
        Object.keys(OPTIONS)
          .filter((rule) => PLUGINS.includes(pluginOf(rule)))
          .map((rule) => [rule, on(rule)])
      ),
      'local/no-layout-read-before-resize-observer': 'error',
      ...offRules('root')
    },
    overrides: [
      ...KINDS.map((kind) => ({
        files: kind.files,
        ...(kind.excludeFiles && { excludeFiles: kind.excludeFiles }),
        ...(kind.plugins && { plugins: [...PLUGINS, ...kind.plugins] }),
        rules: {
          ...Object.fromEntries(
            RULES.filter((rule) => kind.plugins?.includes(rule.scope)).map((rule) => [
              rule.id,
              on(rule.id)
            ])
          ),
          ...offRules(kind.name)
        }
      })),
      { files: SOURCES, excludeFiles: TESTS, rules: { 'local/no-bare-poll': 'error' } },
      { files: SOURCES, excludeFiles: TESTS, rules: { 'local/no-silent-fetch-catch': 'error' } },
      {
        files: SOURCES,
        excludeFiles: TESTS,
        rules: { 'local/no-dynamic-aria-label-with-pressed': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: [
          'src/lib/navigation/replace-url.ts',
          'src/lib/stores/tab-memory.svelte.ts',
          ...TESTS
        ],
        rules: { 'local/no-goto-replace': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: ['src/lib/auth/capabilities.ts', ...TESTS],
        rules: { 'local/no-role-branch': 'error' }
      },
      {
        files: ['src/**/*.svelte', 'src/routes/**/*.ts'],
        excludeFiles: TESTS,
        rules: { 'local/no-substring-search': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: TESTS,
        rules: { 'local/no-match-in-filter': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: [OPACITY_EXEMPT_FILE, ...TESTS],
        rules: { 'local/no-class-opacity': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: ['src/**/*.spec.ts', ...TESTS],
        rules: { 'local/no-px-font-size': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: ['src/**/*.spec.ts', ...TESTS],
        rules: { 'local/no-px-line-height': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: [`${TAILWIND_V3_EXEMPT_PREFIX}**`, 'src/**/*.spec.ts', ...TESTS],
        rules: { 'local/no-tailwind-v3-utilities': 'error' }
      },
      { files: TESTS, rules: { 'local/no-global-assignment-in-tests': 'error' } },
      {
        files: SOURCES,
        excludeFiles: [
          'src/lib/stores/player.svelte.ts',
          'src/lib/hardware/behaviors/sound.ts',
          ...TESTS
        ],
        rules: { 'local/no-audio-session': 'error' }
      },
      {
        files: SOURCES,
        excludeFiles: ['src/lib/stores/**', ...TESTS],
        rules: { 'local/no-song-scan': 'error', 'local/sideways-scroller': 'error' }
      },
      ...restrictedImportOverrides()
    ]
  };
}

function oxlint(args) {
  try {
    return execFileSync(OXLINT, args, { encoding: 'utf8', maxBuffer: 1 << 30 });
  } catch (error) {
    if (typeof error.stdout !== 'string') throw error;
    return error.stdout;
  }
}

/** Findings per rule per file kind under `config`. */
function findings(config) {
  const probe = '.oxlintrc.probe.json';
  writeFileSync(probe, JSON.stringify(config));
  let diagnostics;
  try {
    ({ diagnostics } = JSON.parse(oxlint(['-c', probe, '-f', 'json', '.'])));
  } finally {
    rmSync(probe);
  }
  const counts = new Map();
  for (const { code, filename, message } of diagnostics) {
    const [, plugin, name] = /^([\w-]+)\((.+)\)$/.exec(code ?? '') ?? [];
    if (!plugin) throw new Error(`${filename}: ${message}`);
    const rule = `${plugin}/${name}`;
    const kind = KINDS.find((k) => k.match(filename)).name;
    const byKind = counts.get(rule) ?? {};
    byKind[kind] = (byKind[kind] ?? 0) + 1;
    counts.set(rule, byKind);
  }
  return counts;
}

/** JSON with a `// note` after each rule that `notes` (rules object → { rule: note }) names. */
function jsonc(value, notes, indent = '') {
  if (Array.isArray(value) && value.some((v) => typeof v === 'object')) {
    const inner = indent + '  ';
    return `[\n${value.map((v) => inner + jsonc(v, notes, inner)).join(',\n')}\n${indent}]`;
  }
  if (!value || typeof value !== 'object' || Array.isArray(value)) return JSON.stringify(value);
  const inner = indent + '  ';
  const noted = notes.get(value) ?? {};
  const entries = Object.entries(value).map(([key, v], i, all) => {
    const comma = i < all.length - 1 ? ',' : '';
    const note = noted[key] ? ` // ${noted[key]}` : '';
    return `${inner}${JSON.stringify(key)}: ${jsonc(v, notes, inner)}${comma}${note}`;
  });
  return entries.length === 0 ? '{}' : `{\n${entries.join('\n')}\n${indent}}`;
}

// Type-aware rules resolve imports through the tsconfig that `svelte-kit sync` writes.
execFileSync('node_modules/.bin/svelte-kit', ['sync']);
const counts = findings(buildConfig({ root: OFF }));
const local = [...counts.keys()].filter((rule) => rule.startsWith('local/'));
if (local.length > 0)
  throw new Error(`fix these first, the local rules stay on: ${local.join(', ')}`);

const off = { root: { ...OFF } };
for (const [rule, byKind] of [...counts].sort(([a], [b]) => a.localeCompare(b))) {
  if (off.root[rule]) continue;
  const kinds = Object.keys(byKind);
  const total = Object.values(byKind).reduce((a, b) => a + b, 0);
  const scope = kinds.length === 1 ? kinds[0] : 'root';
  (off[scope] ??= {})[rule] = `${total} finding${total === 1 ? '' : 's'}`;
}

const config = buildConfig(off);
const notes = new Map([[config.rules, off.root]]);
KINDS.forEach((kind, i) => notes.set(config.overrides[i].rules, off[kind.name] ?? {}));
writeFileSync(OUTPUT, jsonc(config, notes));
execFileSync('node_modules/.bin/oxfmt', [OUTPUT]);

const remaining = oxlint(['--format', 'unix', '.']);
if (remaining.trim()) throw new Error(`${OUTPUT} still reports:\n${remaining}`);

const table = CATEGORIES.map((category) => {
  const inCategory = RULES.filter(
    (rule) => rule.category === category && [...PLUGINS, 'vitest'].includes(rule.scope)
  );
  const offIn = (rule) => Object.keys(off).filter((scope) => rule.id in off[scope]);
  const everywhere = inCategory.filter((rule) => offIn(rule).length === 0).length;
  const offRoot = inCategory.filter((rule) => offIn(rule).includes('root')).length;
  const offKind = inCategory.length - everywhere - offRoot;
  return `${category}: ${inCategory.length} rules, ${everywhere} on, ${offKind} off in one file kind, ${offRoot} off`;
});
console.log(`${OUTPUT} written\n${table.join('\n')}`);

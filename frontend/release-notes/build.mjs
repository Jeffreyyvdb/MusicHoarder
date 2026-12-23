/**
 * The release notes shown in Settings → What's new, read from the git history when the app is
 * built. Commit types already sort every change (`feat`, `fix`, `perf`), the same way
 * semantic-release writes the GitHub releases, so there is no list to keep by hand. Reading
 * history instead of GitHub also covers an edge build, which runs changes no release holds yet.
 *
 * The app imports data.mjs, whose contents the plugin below supplies. The Docker build has neither
 * git nor the repository, so aspire-deploy.yml first runs `node release-notes/build.mjs`, which
 * writes the notes to {@link NOTES_FILE} inside the build context. Any other build reads git
 * itself, and one that cannot (an image built from a plain checkout) ships an empty list, which
 * the page explains.
 */
import { execFileSync } from 'node:child_process';
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

/** @typedef {'feature' | 'performance' | 'fix'} NoteKind */
/** @typedef {{ kind: NoteKind, area: string | null, text: string, pr: number | null, date: string }} ReleaseNote */
/** `version` is null for the changes made after the newest release.
 * @typedef {{ version: string | null, notes: ReleaseNote[] }} Release */
/** @typedef {{ subject: string, body: string, date: string }} Commit */
/** @typedef {{ text?: string, area?: string | null, kind?: NoteKind } | null} NoteOverride */
/** @typedef {Record<string, NoteOverride>} NoteOverrides */

const DATA_MODULE = join(import.meta.dirname, 'data.mjs');
const OVERRIDES_FILE = join(import.meta.dirname, 'overrides.json');
const FRONTEND = join(import.meta.dirname, '..');
const NOTES_FILE = join(FRONTEND, 'release-notes.json');

/** Older releases are on GitHub, which the page links to. */
const MAX_RELEASES = 20;

/** @type {Record<string, NoteKind>} */
const KINDS = { feat: 'feature', perf: 'performance', fix: 'fix' };

/** Scopes about how the project is built, tested, monitored, and deployed: nothing changes in the app. */
const INTERNAL_SCOPES = new Set([
  'build',
  'ci',
  'deploy',
  'deps',
  'deps-dev',
  'docker',
  'infra',
  'lint',
  'observability',
  'perf',
  'release',
  'scripts',
  'test',
  'tooling',
  'workflow',
  'workflows'
]);

/** Scopes that name a layer of the code, which says nothing to a reader. */
const LAYER_SCOPES = new Set(['api', 'frontend', 'ui']);

/**
 * Subjects for internal workflow housekeeping, bots, or index-only database changes that mean
 * nothing to an end user.
 */
const INTERNAL_SUBJECT_RE =
  /\b(?:stitch\s+pr|pr\s+batch|merge_group|dependabot|renovate|\[bot\])\b|\bindexes?\s+concurrently\b|^(?:add|build|create|drop)\s+(?:a\s+|an\s+|the\s+)?(?:db|database|sql|postgres|pg|composite|dedicated|timestamp|partial)?\s*index(?:es)?\b/i;

/** @type {NoteOverrides} */
const DEFAULT_OVERRIDES = existsSync(OVERRIDES_FILE)
  ? JSON.parse(readFileSync(OVERRIDES_FILE, 'utf8'))
  : {};

/**
 * The note a commit makes, or null when it changes nothing in the app.
 *
 * A pull request merged with a merge commit carries its title in the body, not the subject.
 *
 * @param {Commit} commit - One first-parent commit.
 * @param {NoteOverrides} [overrides] - Optional PR-keyed overrides (defaults to overrides.json).
 * @returns {ReleaseNote | null} The note, if there is one to show.
 */
export function toNote({ subject, body, date }, overrides = DEFAULT_OVERRIDES) {
  const merge = /^Merge pull request #(\d+) /.exec(subject);
  const title = merge ? (body.trim().split('\n')[0] ?? '') : subject;
  const parsed = /^(\w+)(?:\(([^)]*)\))?!?:\s*(.+?)(?:\s*\(#(\d+)\))?$/.exec(title);
  if (!parsed) return null;

  const [, type, scope = '', text, squashedPr] = parsed;
  if (!Object.hasOwn(KINDS, type) || INTERNAL_SCOPES.has(scope)) return null;
  const pr = merge?.[1] ?? squashedPr;
  const prNumber = pr ? Number(pr) : null;
  const hasOverride = prNumber !== null && Object.hasOwn(overrides, String(prNumber));
  const override = hasOverride ? overrides[String(prNumber)] : undefined;
  if (override === null) return null;
  if (!hasOverride && INTERNAL_SUBJECT_RE.test(text)) return null;

  const defaultArea = scope && !LAYER_SCOPES.has(scope) ? scope : null;
  return {
    kind: override?.kind ?? KINDS[type],
    area: override && override.area !== undefined ? override.area : defaultArea,
    text: override?.text ?? text[0].toUpperCase() + text.slice(1),
    pr: prNumber,
    date
  };
}

/** @type {(cwd: string, ...args: string[]) => string} */
function git(cwd, ...args) {
  return execFileSync('git', args, {
    cwd,
    encoding: 'utf8',
    maxBuffer: 64 * 1024 * 1024,
    stdio: ['ignore', 'pipe', 'pipe']
  });
}

/** @type {(cwd: string, range: string, overrides: NoteOverrides) => ReleaseNote[]} */
function notesIn(cwd, range, overrides) {
  // First parents only: one entry per merged pull request, not one per commit on its branch.
  const log = git(cwd, 'log', '--first-parent', '--format=%s%x1f%cs%x1f%b%x1e', range);
  return log
    .split('\u001e')
    .map((record) => record.trim())
    .filter(Boolean)
    .flatMap((record) => {
      const [subject, date, body = ''] = record.split('\u001f');
      return toNote({ subject, date, body }, overrides) ?? [];
    });
}

/**
 * The newest releases contained in HEAD, newest first, led by what HEAD holds beyond them.
 * Releases that only changed internals are left out.
 *
 * @param {string} [cwd] - A folder of the repository to read.
 * @param {NoteOverrides} [overrides] - Optional PR-keyed overrides (defaults to overrides.json).
 * @returns {Release[]} Empty when no release is tagged.
 */
export function readReleases(cwd = FRONTEND, overrides = DEFAULT_OVERRIDES) {
  const tags = git(cwd, 'tag', '--merged', 'HEAD', '--list', 'v[0-9]*', '--sort=-v:refname')
    .split('\n')
    .filter(Boolean);
  if (tags.length === 0) return [];

  /** @type {Release[]} */
  const releases = [{ version: null, notes: notesIn(cwd, `${tags[0]}..HEAD`, overrides) }];
  for (const [i, tag] of tags.slice(0, MAX_RELEASES).entries()) {
    const range = i + 1 < tags.length ? `${tags[i + 1]}..${tag}` : tag;
    releases.push({ version: tag.slice(1), notes: notesIn(cwd, range, overrides) });
  }
  return releases.filter((release) => release.notes.length > 0);
}

/** @type {() => import('vite').Plugin} */
export function releaseNotes() {
  return {
    name: 'release-notes',
    load(id) {
      if (id !== DATA_MODULE) return null;
      if (existsSync(NOTES_FILE)) return `export default ${readFileSync(NOTES_FILE, 'utf8')}`;
      try {
        return `export default ${JSON.stringify(readReleases())}`;
      } catch (err) {
        this.warn(
          `No release notes in this build: ${err instanceof Error ? err.message : String(err)}`
        );
        return 'export default []';
      }
    }
  };
}

if (process.argv[1] === import.meta.filename) {
  const releases = readReleases();
  if (releases.length === 0) throw new Error('No release tags in this checkout (is it shallow?)');
  writeFileSync(NOTES_FILE, JSON.stringify(releases));
  console.log(`${releases.length} releases written to ${NOTES_FILE}`);
}

import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { readReleases, toNote } from './build.mjs';

const note = (subject: string, body = '', overrides?: Parameters<typeof toNote>[1]) =>
  toNote({ subject, body, date: '2026-12-22' }, overrides);

describe('toNote', () => {
  it('sorts features, speed-ups and fixes, with the area and pull request', () => {
    expect(note('feat(lyrics): offer a transcription (#1190)')).toEqual({
      kind: 'feature',
      area: 'lyrics',
      text: 'Offer a transcription',
      pr: 1190,
      date: '2026-12-22'
    });
    expect(note('perf(share): load faster')).toMatchObject({ kind: 'performance', pr: null });
    expect(note('fix!: drop the old player (#7)')).toMatchObject({
      kind: 'fix',
      area: null,
      pr: 7
    });
  });

  it('reads the title of a merged pull request from the body', () => {
    expect(
      note(
        'Merge pull request #652 from someone/fix/pause',
        'fix(mobile): music keeps playing\n\nMore'
      )
    ).toMatchObject({ kind: 'fix', area: 'mobile', text: 'Music keeps playing', pr: 652 });
  });

  it('names no area for a scope that is only a layer of the code', () => {
    expect(note('feat(frontend): a queue')?.area).toBeNull();
  });

  it.each([
    'chore: tidy',
    'docs: explain',
    'Bump the nuget group',
    'fix(ci): pin an action',
    'fix(deps): bump svelte',
    'perf(docker): cut what a small change rebuilds',
    'feat(observability): export background work as OTel gauges',
    'fix(workflow): adjust concurrency group',
    'fix: close the follow-ups from the Stitch PR batch (#9001)',
    'fix: rename param and enable merge_group in CI (#9002)',
    'fix: dependabot bump transitive package (#9003)',
    'fix: build history-feed indexes CONCURRENTLY in migration (#9004)',
    'perf: add composite index on songs table (#9005)'
  ])('leaves out %s', (subject) => {
    expect(note(subject, '', {})).toBeNull();
  });

  it('does not falsely exclude user-facing commits that mention index', () => {
    expect(
      note('fix(library): refuse a file TagLib indexes out of bounds (#1035)', '', {})
    ).toMatchObject({
      kind: 'fix',
      area: 'library',
      text: 'Refuse a file TagLib indexes out of bounds',
      pr: 1035
    });
  });

  it('applies pull request overrides to hide or rewrite notes', () => {
    const overrides = {
      '5001': null,
      '5002': { text: 'Make shared links load faster', area: 'share' },
      '5003': { text: 'Improve contrast on destructive borders', area: null, kind: 'fix' as const },
      '5004': { text: 'Rewrite merged PR title' }
    };

    expect(note('fix: internal cleanup (#5001)', '', overrides)).toBeNull();
    expect(note('perf(api): decouple /share/[token] (#5002)', '', overrides)).toEqual({
      kind: 'performance',
      area: 'share',
      text: 'Make shared links load faster',
      pr: 5002,
      date: '2026-12-22'
    });
    expect(note('feat(a11y): add destructive border token (#5003)', '', overrides)).toEqual({
      kind: 'fix',
      area: null,
      text: 'Improve contrast on destructive borders',
      pr: 5003,
      date: '2026-12-22'
    });
    expect(
      note('Merge pull request #5004 from user/branch', 'feat(lyrics): raw title', overrides)
    ).toEqual({
      kind: 'feature',
      area: 'lyrics',
      text: 'Rewrite merged PR title',
      pr: 5004,
      date: '2026-12-22'
    });
  });

  it('falls back to the formatted commit subject when unmapped or without a PR number', () => {
    const overrides = { '5001': null };

    expect(note('feat(player): remember volume across restarts (#5999)', '', overrides)).toEqual({
      kind: 'feature',
      area: 'player',
      text: 'Remember volume across restarts',
      pr: 5999,
      date: '2026-12-22'
    });
    expect(note('fix(queue): keep playing after skip', '', overrides)).toEqual({
      kind: 'fix',
      area: 'queue',
      text: 'Keep playing after skip',
      pr: null,
      date: '2026-12-22'
    });
  });

  it('loads the checked-in overrides.json by default', () => {
    expect(note('fix: close the follow-ups from the Stitch PR batch (#1421)')).toBeNull();
    expect(
      note('perf(share): decouple /share/[token] with standalone audio controller (#1368)')
    ).toMatchObject({
      kind: 'performance',
      area: 'share',
      text: 'Shared track links load faster with a lighter player',
      pr: 1368
    });
  });
});

describe('readReleases', () => {
  let repo: string;
  const git = (...args: string[]) =>
    execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.com', ...args], {
      cwd: repo,
      stdio: 'pipe'
    });
  const commit = (subject: string) =>
    git('-c', 'commit.gpgsign=false', 'commit', '--no-verify', '--allow-empty', '-m', subject);

  beforeEach(() => {
    // Inside a git hook, GIT_DIR names this repository, and the commits below would land in it.
    for (const name of ['GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE']) vi.stubEnv(name, undefined);
    repo = mkdtempSync(join(tmpdir(), 'release-notes-'));
    git('init', '-q');
  });
  afterEach(() => {
    vi.unstubAllEnvs();
    rmSync(repo, { recursive: true, force: true });
  });

  const summary = () => readReleases(repo).map((r) => [r.version, r.notes.map((n) => n.text)]);

  it('groups changes by version, newest first, led by the unreleased ones', () => {
    commit('feat: one');
    git('tag', 'v1.9.0');
    commit('fix: two');
    git('tag', 'v1.10.0');
    commit('perf: three');
    commit('fix: four');

    expect(summary()).toEqual([
      [null, ['Four', 'Three']],
      ['1.10.0', ['Two']],
      ['1.9.0', ['One']]
    ]);
  });

  it('leaves out a release with nothing to tell, and the unreleased group on a release build', () => {
    commit('feat: one');
    git('tag', 'v1.0.0');
    commit('chore: tidy');
    git('tag', 'v1.0.1');

    expect(summary()).toEqual([['1.0.0', ['One']]]);
  });

  it('drops a release when overrides or exclusion rules hide every entry in it', () => {
    commit('feat: kept (#10)');
    git('tag', 'v1.0.0');
    commit('fix: hidden by override (#11)');
    commit('perf(docker): hidden by scope (#12)');
    commit('fix: close the follow-ups from the Stitch PR batch (#13)');
    git('tag', 'v1.0.1');

    const result = readReleases(repo, { '11': null }).map((r) => [
      r.version,
      r.notes.map((n) => n.text)
    ]);
    expect(result).toEqual([['1.0.0', ['Kept']]]);
  });
});

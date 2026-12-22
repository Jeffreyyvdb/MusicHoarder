import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { readReleases, toNote } from './build.mjs';

const note = (subject: string, body = '') => toNote({ subject, body, date: '2026-12-22' });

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
    'fix(deps): bump svelte'
  ])('leaves out %s', (subject) => {
    expect(note(subject)).toBeNull();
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
});

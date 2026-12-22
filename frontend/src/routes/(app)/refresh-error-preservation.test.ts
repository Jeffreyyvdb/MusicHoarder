import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';

const SRC_ROOT = resolve(import.meta.dirname, '../..');
const readSrc = (rel: string) => readFileSync(resolve(SRC_ROOT, rel), 'utf8');

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/stats'),
    data: {
      user: {
        id: 'u1',
        email: 'admin@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: ['DownloadMusic']
      }
    }
  }
}));

const { default: StatsPage } = await import('./stats/+page.svelte');
const { default: ShareLinksV2 } = await import('#lib/components/v2/ShareLinksV2.svelte');
const { default: SongReportsV2 } = await import('#lib/components/v2/SongReportsV2.svelte');
const { default: GraderTrialPage } = await import('./grader-trial/+page.svelte');
const { default: QualityPage } = await import('./quality/+page.svelte');
const { default: AlbumQualityPage } = await import('./album-quality/+page.svelte');

describe('Refreshable views preserve loaded data on refresh error', () => {
  it('renders all six views cleanly in their initial loading state without error or empty fallbacks', () => {
    const stats = render(StatsPage).body;
    expect(stats).toContain('Loading library stats…');
    expect(stats).not.toContain('role="alert"');
    expect(stats).not.toContain('Nothing indexed yet');

    const shares = render(ShareLinksV2).body;
    expect(shares).toContain('Loading share links…');
    expect(shares).not.toContain('role="alert"');
    expect(shares).not.toContain('No share links yet');

    const reports = render(SongReportsV2).body;
    expect(reports).toContain('Loading reported downloads…');
    expect(reports).not.toContain('role="alert"');
    expect(reports).not.toContain('No reported downloads');

    const trial = render(GraderTrialPage).body;
    expect(trial).toContain('Grader trial');
    expect(trial).not.toContain('role="alert"');

    const quality = render(QualityPage).body;
    expect(quality).toContain('Loading quality rollups…');
    expect(quality).not.toContain('role="alert"');

    const albumQuality = render(AlbumQualityPage).body;
    expect(albumQuality).toContain('Loading album grades…');
    expect(albumQuality).not.toContain('role="alert"');
    expect(albumQuality).not.toContain('No album grades yet.');
  });

  it('stats/+page.svelte separates initial row error from inline refresh banner above preserved data', () => {
    const src = readSrc('routes/(app)/stats/+page.svelte');

    const initialErrIdx = src.indexOf('{#if error && !data}');
    const skeletonIdx = src.indexOf('{:else if loading && !data}');
    const dataIdx = src.indexOf('{:else if data}');
    const bannerIdx = src.indexOf('variant="banner"');
    const highlightsIdx = src.indexOf('header="Highlights"');

    expect(initialErrIdx).toBeGreaterThan(-1);
    expect(skeletonIdx).toBeGreaterThan(initialErrIdx);
    expect(dataIdx).toBeGreaterThan(skeletonIdx);
    expect(bannerIdx).toBeGreaterThan(dataIdx);
    expect(highlightsIdx).toBeGreaterThan(bannerIdx);

    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('variant="row"');
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('retrying={loading}');
    expect(src.slice(dataIdx, highlightsIdx)).toContain('{#if error}');
    expect(src.slice(dataIdx, highlightsIdx)).toContain('retrying={loading}');
    // headerMeta stays derived from data even when error is set.
    expect(src).toMatch(/const headerMeta = \$derived\(\s*data\s*\?/);
  });

  it('ShareLinksV2.svelte tracks successful initial load separately, preserves headerMeta on refresh error, and keeps 403 handling', () => {
    const src = readSrc('lib/components/v2/ShareLinksV2.svelte');

    // loaded = true happens inside try, not finally.
    const loadFn = src.slice(src.indexOf('async function load()'), src.indexOf('$effect(() => {'));
    const tryBlock = loadFn.slice(loadFn.indexOf('try {'), loadFn.indexOf('} catch (e) {'));
    const catchBlock = loadFn.slice(loadFn.indexOf('} catch (e) {'), loadFn.indexOf('} finally {'));
    const finallyBlock = loadFn.slice(loadFn.indexOf('} finally {'));

    expect(tryBlock).toContain('loaded = true;');
    expect(finallyBlock).not.toContain('loaded = true');
    expect(catchBlock).toContain('e instanceof ApiError && e.status === 403');
    expect(catchBlock).toContain('forbidden = true;');
    expect(catchBlock).toContain('rows = [];');
    expect(catchBlock).toContain('loaded = false;');

    // headerMeta does not clear on refresh error once loaded.
    const headerMetaBlock = src.slice(
      src.indexOf('const headerMeta = $derived.by'),
      src.indexOf('const tabs = $derived')
    );
    expect(headerMetaBlock).not.toContain('if (forbidden || error)');
    expect(headerMetaBlock).toContain('if (forbidden) return undefined;');
    expect(headerMetaBlock).toContain('if (!loaded) return error ? undefined : null;');

    // Template separates initial row error from banner above preserved list.
    const forbiddenIdx = src.indexOf('{#if forbidden}');
    const initialErrIdx = src.indexOf('{:else if error && !loaded}');
    const skeletonIdx = src.indexOf('{:else if !loaded}');
    const loadedBranchIdx = src.indexOf('{:else}', skeletonIdx);
    const bannerIdx = src.indexOf('variant="banner"');
    const emptyStateIdx = src.indexOf('<EmptyState', loadedBranchIdx);

    expect(forbiddenIdx).toBeGreaterThan(-1);
    expect(initialErrIdx).toBeGreaterThan(forbiddenIdx);
    expect(skeletonIdx).toBeGreaterThan(initialErrIdx);
    expect(loadedBranchIdx).toBeGreaterThan(skeletonIdx);
    expect(bannerIdx).toBeGreaterThan(loadedBranchIdx);
    expect(emptyStateIdx).toBeGreaterThan(bannerIdx);
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('variant="row"');
  });

  it('SongReportsV2.svelte tracks successful initial load separately and preserves headerMeta and reports on refresh error', () => {
    const src = readSrc('lib/components/v2/SongReportsV2.svelte');

    const loadFn = src.slice(src.indexOf('async function load()'), src.indexOf('$effect(() => {'));
    const tryBlock = loadFn.slice(loadFn.indexOf('try {'), loadFn.indexOf('} catch (e) {'));
    const finallyBlock = loadFn.slice(loadFn.indexOf('} finally {'));

    expect(tryBlock).toContain('loaded = true;');
    expect(finallyBlock).not.toContain('loaded = true');

    // headerMeta stays populated when loaded is true even if error is set.
    const headerMetaBlock = src.slice(
      src.indexOf('const headerMeta = $derived('),
      src.indexOf('function metaLine(')
    );
    expect(headerMetaBlock).not.toContain('loaded && !error');
    expect(headerMetaBlock).toContain('loaded');

    const initialErrIdx = src.indexOf('{#if error && !loaded}');
    const skeletonIdx = src.indexOf('{:else if !loaded}');
    const loadedBranchIdx = src.indexOf('{:else}', skeletonIdx);
    const bannerIdx = src.indexOf('variant="banner"');
    const reportsSectionIdx = src.indexOf('header="Reports"');

    expect(initialErrIdx).toBeGreaterThan(-1);
    expect(skeletonIdx).toBeGreaterThan(initialErrIdx);
    expect(loadedBranchIdx).toBeGreaterThan(skeletonIdx);
    expect(bannerIdx).toBeGreaterThan(loadedBranchIdx);
    expect(reportsSectionIdx).toBeGreaterThan(bannerIdx);
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('variant="row"');
  });

  it('grader-trial/+page.svelte preserves active tab data on refresh error and resets stale state on tab switch', () => {
    const src = readSrc('routes/(app)/grader-trial/+page.svelte');

    // Tab race guard preserved in load().
    expect(src).toContain('if (forKind !== kind) return;');

    // selectKind resets report, queue, error, and unsupported when switching tabs.
    const selectKindFn = src.slice(
      src.indexOf('function selectKind('),
      src.indexOf('async function act(')
    );
    expect(selectKindFn).toContain('if (next === kind) return;');
    expect(selectKindFn).toContain('report = null;');
    expect(selectKindFn).toContain('queue = [];');
    expect(selectKindFn).toContain('error = null;');
    expect(selectKindFn).toContain('unsupported = {};');

    const initialErrIdx = src.indexOf('{#if error && !report}');
    const skeletonIdx = src.indexOf('{:else if loading && !report}');
    const reportIdx = src.indexOf('{:else if report}');
    const bannerIdx = src.indexOf('variant="banner"');
    const labelSectionIdx = src.indexOf('header="Label"');

    expect(initialErrIdx).toBeGreaterThan(-1);
    expect(skeletonIdx).toBeGreaterThan(initialErrIdx);
    expect(reportIdx).toBeGreaterThan(skeletonIdx);
    expect(bannerIdx).toBeGreaterThan(reportIdx);
    expect(labelSectionIdx).toBeGreaterThan(bannerIdx);
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('variant="row"');
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('announceChannel="grader-trial-error"');
    expect(src.slice(reportIdx, labelSectionIdx)).toContain('announceChannel="grader-trial-error"');
  });

  it('quality/+page.svelte preserves AbortController cancellation, tracks isLoading on retry, and renders banner over loaded rollups', () => {
    const src = readSrc('routes/(app)/quality/+page.svelte');

    const loadOverviewFn = src.slice(
      src.indexOf('async function loadOverview()'),
      src.indexOf('onMount(() => {')
    );
    expect(loadOverviewFn).toContain('overviewController?.abort();');
    expect(loadOverviewFn).toContain('const controller = new AbortController();');
    expect(loadOverviewFn).toContain('isLoading = true;');
    expect(loadOverviewFn).toContain(
      'if (destroyed || controller.signal.aborted || isAbortError(e)) return;'
    );

    const initialErrIdx = src.indexOf('{#if error && !(overview && lib)}');
    const loadingIdx = src.indexOf('{:else if isLoading && !(overview && lib)}');
    const loadedIdx = src.indexOf('{:else if overview && lib}');
    const bannerIdx = src.indexOf('variant="banner"');
    const statusCardsIdx = src.indexOf('<QualityStatusCards');

    expect(initialErrIdx).toBeGreaterThan(-1);
    expect(loadingIdx).toBeGreaterThan(initialErrIdx);
    expect(loadedIdx).toBeGreaterThan(loadingIdx);
    expect(bannerIdx).toBeGreaterThan(loadedIdx);
    expect(statusCardsIdx).toBeGreaterThan(bannerIdx);
    expect(src.slice(initialErrIdx, loadingIdx)).toContain('variant="row"');
  });

  it('album-quality/+page.svelte preserves overview on refresh error, guards skeletons, and renders banner over summary', () => {
    const src = readSrc('routes/(app)/album-quality/+page.svelte');

    const loadFn = src.slice(src.indexOf('async function load()'), src.indexOf('onMount(() => {'));
    const catchBlock = loadFn.slice(loadFn.indexOf('} catch (e) {'), loadFn.indexOf('} finally {'));
    expect(catchBlock).not.toContain('overview = null');

    const initialErrIdx = src.indexOf('{#if error && (!overview || lib === undefined)}');
    const skeletonIdx = src.indexOf('{:else if loading && (!overview || lib === undefined)}');
    const emptyIdx = src.indexOf('{:else if !overview || lib === undefined}');
    const loadedIdx = src.indexOf('{:else}', emptyIdx);
    const bannerIdx = src.indexOf('variant="banner"');
    const summaryIdx = src.indexOf('header="Summary"');

    expect(initialErrIdx).toBeGreaterThan(-1);
    expect(skeletonIdx).toBeGreaterThan(initialErrIdx);
    expect(emptyIdx).toBeGreaterThan(skeletonIdx);
    expect(loadedIdx).toBeGreaterThan(emptyIdx);
    expect(bannerIdx).toBeGreaterThan(loadedIdx);
    expect(summaryIdx).toBeGreaterThan(bannerIdx);
    expect(src.slice(initialErrIdx, skeletonIdx)).toContain('variant="row"');
  });

  it('renders LoadErrorState banner and row variants with disabled Retry while retrying', () => {
    const rowIdle = render(LoadErrorState, {
      props: {
        variant: 'row',
        title: "Couldn't load stats",
        detail: '503 Service Unavailable',
        onRetry: vi.fn(),
        retrying: false
      }
    }).body;
    expect(rowIdle).toContain('data-slot="grouped-list-row"');
    expect(rowIdle).toContain('role="alert"');
    expect(rowIdle).toContain('503 Service Unavailable');
    expect(rowIdle).not.toContain('aria-disabled="true"');
    expect(rowIdle).not.toContain('aria-busy="true"');

    const bannerRetrying = render(LoadErrorState, {
      props: {
        variant: 'banner',
        title: "Couldn't refresh stats",
        detail: '503 Service Unavailable',
        onRetry: vi.fn(),
        retrying: true
      }
    }).body;
    expect(bannerRetrying).not.toContain('data-slot="grouped-list-row"');
    expect(bannerRetrying).toContain('role="alert"');
    expect(bannerRetrying).toContain("Couldn't refresh stats");
    expect(bannerRetrying).toContain('503 Service Unavailable');
    expect(bannerRetrying).toContain('aria-disabled="true"');
    expect(bannerRetrying).toContain('aria-busy="true"');
  });
});

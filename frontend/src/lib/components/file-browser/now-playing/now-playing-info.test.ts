import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummary, ApiSong, SongQualityGradeView } from '#lib/api-client.ts';

vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

vi.mock('$app/env', () => ({ browser: false }));

const { default: NowPlayingInfo } = await import('./NowPlayingInfo.svelte');

const here = dirname(fileURLToPath(import.meta.url));
const infoSource = readFileSync(resolve(here, 'NowPlayingInfo.svelte'), 'utf8');
const trackPanelSource = readFileSync(resolve(here, '../TrackPanel.svelte'), 'utf8');

function extractFunctionBlock(source: string, name: string): string {
  const start = source.indexOf(`async function ${name}(`);
  expect(start, `expected async function ${name} in NowPlayingInfo.svelte`).toBeGreaterThan(-1);
  const nextFn = source.indexOf('\n  async function ', start + 1);
  const nextEffect = source.indexOf('\n  $effect(', start + 1);
  const nextConst = source.indexOf('\n  const ', start + 1);
  const nextFunction = source.indexOf('\n  function ', start + 1);
  const candidates = [nextFn, nextEffect, nextConst, nextFunction].filter((i) => i > start);
  const end = candidates.length ? Math.min(...candidates) : source.length;
  return source.slice(start, end);
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeSong(id: number): ApiSong {
  return {
    id,
    sourcePath: `/inbox/track-${id}.flac`,
    destinationPath: `/library/Artist/Album/0${id} - Track ${id}.flac`,
    fileName: `track-${id}.flac`,
    fileSizeBytes: 12_345_678,
    artist: 'Test Artist',
    album: 'Test Album',
    title: `Track ${id}`,
    trackNumber: id,
    durationSeconds: 210,
    enrichmentStatus: 'Matched',
    isBuilt: true
  } as ApiSong;
}

function makeAlbum(song: ApiSong): AlbumSummary {
  return {
    key: 'Artist/Album',
    folderKeys: ['Artist/Album'],
    nameKey: 'test artist::test album',
    title: 'Test Album',
    artist: 'Test Artist',
    year: 2025,
    trackCount: 2,
    durationSeconds: 420,
    byteSize: 24_691_356,
    genre: 'Electronic',
    label: 'Test Label',
    catalogNumber: 'CAT-001',
    upc: null,
    musicBrainzReleaseId: null,
    coverUrl: null,
    songs: [song]
  } as unknown as AlbumSummary;
}

describe('NowPlayingInfo rendering and persistent mount contract', () => {
  it('renders Details and section tabs for owners without throwing', () => {
    const song = makeSong(1);
    const { body } = render(NowPlayingInfo, {
      props: {
        album: makeAlbum(song),
        song,
        trackIndex: 0,
        active: true,
        isOwner: true,
        trackTitle: 'Track 1',
        trackArtist: 'Test Artist',
        artistHref: '/artist/test',
        albumHref: '/album/test',
        lyricsStatus: 'NotFetched',
        formatLabel: 'FLAC 1411',
        onNavigate: vi.fn()
      }
    });

    expect(body).toContain('role="tablist"');
    expect(body).toContain('Details');
    expect(body).toContain('Fingerprint');
    expect(body).toContain('Enrichment');
    expect(body).toContain('Track 1');
  });

  it('keeps NowPlayingInfo persistently mounted in TrackPanel without {#key song.id}', () => {
    const mountIndex = trackPanelSource.indexOf('<NowPlayingInfo');
    expect(mountIndex).toBeGreaterThan(-1);
    const surrounding = trackPanelSource.slice(Math.max(0, mountIndex - 300), mountIndex + 300);
    expect(surrounding).toContain("content !== 'info' && 'hidden'");
    expect(surrounding).not.toContain('{#key song.id}');
  });
});

describe('NowPlayingInfo track-change reset, timer cleanup, and scoping contracts', () => {
  it('resets all transient action states and clears timers in a song.id $effect without resetting chosenSection', () => {
    const resetEffectMatch = infoSource.match(
      /\$effect\(\(\) => \{\s*void song\.id;[\s\S]*?return \(\) => \{\s*clearActionTimers\(\);\s*\};\s*\}\);/
    );
    expect(resetEffectMatch, 'expected song.id reset $effect with timer cleanup').not.toBeNull();
    const body = resetEffectMatch![0];

    expect(body).toContain('clearActionTimers();');
    expect(body).toContain("resetState = 'idle';");
    expect(body).toContain('resetError = null;');
    expect(body).toContain("enrichState = 'idle';");
    expect(body).toContain('enrichOutcome = null;');
    expect(body).toContain('enrichError = null;');
    expect(body).toContain('upgradeRequesting = false;');
    expect(body).toContain('upgradeError = null;');
    expect(body).toContain('gradeBusy = false;');
    expect(body).toContain('gradeError = null;');
    expect(body).toContain('copied = false;');
    expect(body).toContain('confirmResetOpen = false;');
    expect(body).not.toContain('chosenSection');
  });

  it('tracks copy, reset, and enrich timers and clears all of them in clearActionTimers()', () => {
    expect(infoSource).toContain('let copyTimer: ReturnType<typeof setTimeout> | null = null;');
    expect(infoSource).toContain('let resetTimer: ReturnType<typeof setTimeout> | null = null;');
    expect(infoSource).toContain('let enrichTimer: ReturnType<typeof setTimeout> | null = null;');
    expect(infoSource).toContain('clearTimeout(copyTimer)');
    expect(infoSource).toContain('clearTimeout(resetTimer)');
    expect(infoSource).toContain('clearTimeout(enrichTimer)');
    // Every setTimeout in NowPlayingInfo should be assigned to a tracked timer variable.
    expect(infoSource).not.toMatch(/^\s*setTimeout\(/m);
  });

  it('scopes AI quality and upgrade state to the active song', () => {
    expect(infoSource).toContain(
      'const songQuality = $derived(qualityLoadedId === song.id ? quality : null);'
    );
    expect(infoSource).not.toContain('enrichmentDetail?.upgrade');
    expect(infoSource).toContain('const u = songDetail?.upgrade;');
    expect(infoSource).toContain('songDetail?.upgrade?.active');
    expect(infoSource).toContain('{#if songQuality?.graded}');
    expect(infoSource).not.toContain('{#if quality?.graded}');
  });

  it('guards all five async action handlers with captured const id = song.id and stale-track checks', () => {
    const upgradeFn = extractFunctionBlock(infoSource, 'handleFindBetterQuality');
    expect(upgradeFn).toContain('const id = song.id;');
    expect(upgradeFn).toContain('soulseek.requestUpgrade({ songId: id })');
    expect(upgradeFn).toContain('loadEnrichmentDetail(id, section)');
    expect(upgradeFn).not.toContain('songId: song.id');
    expect(upgradeFn).toContain('if (id !== song.id) return;');
    expect(upgradeFn).toContain('if (id === song.id)');

    const copyFn = extractFunctionBlock(infoSource, 'handleCopyDossier');
    expect(copyFn).toContain('const id = song.id;');
    expect(copyFn).toContain('copyQualitySongDossier(id)');
    expect(copyFn).toContain('if (id !== song.id) return;');
    expect(copyFn).toContain("toast.error('Failed to copy dossier')");
    expect(copyFn).toContain("channel: 'now-playing-copy'");

    const gradeFn = extractFunctionBlock(infoSource, 'handleGradeNow');
    expect(gradeFn).toContain('const id = song.id;');
    expect(gradeFn).toContain('gradeSong(id)');
    expect(gradeFn).toContain('fetchSongQualityGrade(id)');
    expect(gradeFn).toContain('if (id !== song.id) return;');
    expect(gradeFn).toContain('if (id === song.id)');
    expect(gradeFn).toContain('gradeError = message;');
    expect(gradeFn).toContain('toast.error(message);');
    expect(gradeFn).toContain("channel: 'now-playing-grade'");

    const resetFn = extractFunctionBlock(infoSource, 'handleResetEnrichment');
    expect(resetFn).toContain('const id = song.id;');
    expect(resetFn).toContain('resetSongEnrichment(id)');
    expect(resetFn).toContain('if (id !== song.id) return;');
    expect(resetFn).toContain('resetTimer = setTimeout(');

    const enrichFn = extractFunctionBlock(infoSource, 'handleEnrichNow');
    expect(enrichFn).toContain('const id = song.id;');
    expect(enrichFn).toContain('enrichSong(id, true)');
    expect(enrichFn).toContain('if (id !== song.id) return;');
    expect(enrichFn).toContain('enrichTimer = setTimeout(');
  });

  it('renders inline gradeError footer on the AI quality GroupedList.Section', () => {
    expect(infoSource).toContain(
      '<GroupedList.Section header="AI quality" footer={gradeError ?? undefined}>'
    );
  });
});

/**
 * Mirrors the exact transient state, timer cleanup, track-ID guards, and error reporting wired
 * in NowPlayingInfo.svelte so we can deterministically exercise async races and fake timers.
 */
function createNowPlayingActionHarness(initialSongId: number) {
  let currentSongId = initialSongId;
  const chosenSection: 'details' | 'fingerprint' | 'enrichment' = 'enrichment';
  let loadedSongId: number | null = initialSongId;
  let quality: SongQualityGradeView | null = null;
  let qualityLoadedId: number | null = null;

  let resetState: 'idle' | 'loading' | 'success' | 'error' = 'idle';
  let resetError: string | null = null;
  let enrichState: 'idle' | 'loading' | 'success' | 'error' = 'idle';
  let enrichOutcome: string | null = null;
  let enrichError: string | null = null;
  let upgradeRequesting = false;
  let upgradeError: string | null = null;
  let gradeBusy = false;
  let gradeError: string | null = null;
  let copied = false;
  let confirmResetOpen = false;

  let copyTimer: ReturnType<typeof setTimeout> | null = null;
  let resetTimer: ReturnType<typeof setTimeout> | null = null;
  let enrichTimer: ReturnType<typeof setTimeout> | null = null;

  const deps = {
    requestUpgrade: vi.fn<(args: { songId: number }) => Promise<void>>(),
    loadEnrichmentDetail: vi.fn<(id: number) => Promise<void>>(),
    gradeSong: vi.fn<(id: number) => Promise<void>>(),
    fetchSongQualityGrade: vi.fn<(id: number) => Promise<SongQualityGradeView>>(),
    resetSongEnrichment: vi.fn<(id: number) => Promise<void>>(),
    enrichSong: vi.fn<(id: number, reset: boolean) => Promise<{ outcome: string }>>(),
    copyQualitySongDossier: vi.fn<(id: number) => Promise<void>>(),
    onResetEnrichment: vi.fn<() => void>(),
    toastError: vi.fn<(msg: string) => void>(),
    announce:
      vi.fn<(msg: string, opts: { politeness: 'polite' | 'assertive'; channel: string }) => void>()
  };

  function clearActionTimers() {
    if (copyTimer !== null) {
      clearTimeout(copyTimer);
      copyTimer = null;
    }
    if (resetTimer !== null) {
      clearTimeout(resetTimer);
      resetTimer = null;
    }
    if (enrichTimer !== null) {
      clearTimeout(enrichTimer);
      enrichTimer = null;
    }
  }

  function switchTrack(nextSongId: number) {
    currentSongId = nextSongId;
    clearActionTimers();
    resetState = 'idle';
    resetError = null;
    enrichState = 'idle';
    enrichOutcome = null;
    enrichError = null;
    upgradeRequesting = false;
    upgradeError = null;
    gradeBusy = false;
    gradeError = null;
    copied = false;
    confirmResetOpen = false;
  }

  function unmount() {
    clearActionTimers();
  }

  async function handleFindBetterQuality() {
    if (upgradeRequesting) return;
    const id = currentSongId;
    upgradeRequesting = true;
    upgradeError = null;
    deps.announce('Searching for better quality…', {
      politeness: 'polite',
      channel: 'now-playing-upgrade'
    });
    try {
      await deps.requestUpgrade({ songId: id });
      if (id !== currentSongId) return;
      loadedSongId = null;
      await deps.loadEnrichmentDetail(id);
    } catch (err) {
      if (id !== currentSongId) return;
      upgradeError = err instanceof Error ? err.message : 'Failed to queue upgrade';
      deps.announce(upgradeError, {
        politeness: 'assertive',
        channel: 'now-playing-upgrade'
      });
    } finally {
      if (id === currentSongId) {
        upgradeRequesting = false;
      }
    }
  }

  async function handleCopyDossier() {
    const id = currentSongId;
    try {
      await deps.copyQualitySongDossier(id);
      if (id !== currentSongId) return;
      copied = true;
      deps.announce('Dossier copied.', {
        politeness: 'polite',
        channel: 'now-playing-copy'
      });
      if (copyTimer !== null) clearTimeout(copyTimer);
      copyTimer = setTimeout(() => {
        copyTimer = null;
        if (id !== currentSongId) return;
        copied = false;
      }, 1500);
    } catch {
      if (id !== currentSongId) return;
      deps.toastError('Failed to copy dossier');
      deps.announce('Failed to copy dossier.', {
        politeness: 'assertive',
        channel: 'now-playing-copy'
      });
    }
  }

  async function handleGradeNow() {
    if (gradeBusy) return;
    const id = currentSongId;
    const songQuality = qualityLoadedId === currentSongId ? quality : null;
    gradeBusy = true;
    gradeError = null;
    deps.announce(songQuality?.graded ? 'Re-grading track…' : 'Grading track…', {
      politeness: 'polite',
      channel: 'now-playing-grade'
    });
    try {
      await deps.gradeSong(id);
      if (id !== currentSongId) return;
      const grade = await deps.fetchSongQualityGrade(id);
      if (id !== currentSongId) return;
      quality = grade;
      qualityLoadedId = id;
      deps.announce(
        grade.graded ? `Graded ${grade.verdict}, score ${grade.score}.` : 'Grading complete.',
        { politeness: 'polite', channel: 'now-playing-grade' }
      );
    } catch (err) {
      if (id !== currentSongId) return;
      const message = err instanceof Error && err.message ? err.message : 'Failed to grade track';
      gradeError = message;
      deps.toastError(message);
      deps.announce('Failed to grade track.', {
        politeness: 'assertive',
        channel: 'now-playing-grade'
      });
    } finally {
      if (id === currentSongId) {
        gradeBusy = false;
      }
    }
  }

  async function handleResetEnrichment() {
    if (resetState === 'loading') return;
    const id = currentSongId;
    resetState = 'loading';
    resetError = null;
    deps.announce('Resetting metadata…', {
      politeness: 'polite',
      channel: 'now-playing-reset'
    });
    try {
      await deps.resetSongEnrichment(id);
      if (id !== currentSongId) return;
      resetState = 'success';
      deps.announce('Metadata reset.', {
        politeness: 'polite',
        channel: 'now-playing-reset'
      });
      deps.onResetEnrichment();
      if (resetTimer !== null) clearTimeout(resetTimer);
      resetTimer = setTimeout(() => {
        resetTimer = null;
        if (id !== currentSongId) return;
        resetState = 'idle';
      }, 3000);
    } catch (err) {
      if (id !== currentSongId) return;
      resetState = 'error';
      resetError = err instanceof Error ? err.message : 'Failed to reset enrichment';
      deps.announce(resetError, {
        politeness: 'assertive',
        channel: 'now-playing-reset'
      });
      if (resetTimer !== null) clearTimeout(resetTimer);
      resetTimer = setTimeout(() => {
        resetTimer = null;
        if (id !== currentSongId) return;
        resetState = 'idle';
        resetError = null;
      }, 5000);
    }
  }

  async function handleEnrichNow() {
    if (enrichState === 'loading') return;
    const id = currentSongId;
    enrichState = 'loading';
    enrichError = null;
    enrichOutcome = null;
    deps.announce('Updating in library…', {
      politeness: 'polite',
      channel: 'now-playing-enrich'
    });
    try {
      const result = await deps.enrichSong(id, true);
      if (id !== currentSongId) return;
      enrichState = 'success';
      enrichOutcome = result.outcome;
      deps.announce(result.outcome || 'Done.', {
        politeness: 'polite',
        channel: 'now-playing-enrich'
      });
      deps.onResetEnrichment();
      if (enrichTimer !== null) clearTimeout(enrichTimer);
      enrichTimer = setTimeout(() => {
        enrichTimer = null;
        if (id !== currentSongId) return;
        enrichState = 'idle';
        enrichOutcome = null;
      }, 4000);
    } catch (err) {
      if (id !== currentSongId) return;
      enrichState = 'error';
      enrichError = err instanceof Error ? err.message : 'Failed to enrich song';
      deps.announce(enrichError, {
        politeness: 'assertive',
        channel: 'now-playing-enrich'
      });
      if (enrichTimer !== null) clearTimeout(enrichTimer);
      enrichTimer = setTimeout(() => {
        enrichTimer = null;
        if (id !== currentSongId) return;
        enrichState = 'idle';
        enrichError = null;
      }, 5000);
    }
  }

  return {
    deps,
    switchTrack,
    unmount,
    handleFindBetterQuality,
    handleCopyDossier,
    handleGradeNow,
    handleResetEnrichment,
    handleEnrichNow,
    openConfirmReset() {
      confirmResetOpen = true;
    },
    get state() {
      return {
        currentSongId,
        chosenSection,
        loadedSongId,
        songQuality: qualityLoadedId === currentSongId ? quality : null,
        resetState,
        resetError,
        enrichState,
        enrichOutcome,
        enrichError,
        upgradeRequesting,
        upgradeError,
        gradeBusy,
        gradeError,
        copied,
        confirmResetOpen
      };
    }
  };
}

describe('NowPlayingInfo action guards, timer cancellation, and visible errors', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it('resets all transient states and preserves chosenSection on track switch', () => {
    const h = createNowPlayingActionHarness(10);
    h.deps.requestUpgrade.mockReturnValue(deferred<undefined>().promise);
    h.deps.gradeSong.mockReturnValue(deferred<undefined>().promise);
    h.deps.resetSongEnrichment.mockReturnValue(deferred<undefined>().promise);
    h.deps.enrichSong.mockReturnValue(deferred<{ outcome: string }>().promise);
    h.deps.copyQualitySongDossier.mockResolvedValue(undefined);

    void h.handleFindBetterQuality();
    void h.handleGradeNow();
    void h.handleResetEnrichment();
    void h.handleEnrichNow();
    h.openConfirmReset();

    expect(h.state.upgradeRequesting).toBe(true);
    expect(h.state.gradeBusy).toBe(true);
    expect(h.state.resetState).toBe('loading');
    expect(h.state.enrichState).toBe('loading');
    expect(h.state.confirmResetOpen).toBe(true);

    h.switchTrack(20);

    expect(h.state).toMatchObject({
      currentSongId: 20,
      chosenSection: 'enrichment',
      resetState: 'idle',
      resetError: null,
      enrichState: 'idle',
      enrichOutcome: null,
      enrichError: null,
      upgradeRequesting: false,
      upgradeError: null,
      gradeBusy: false,
      gradeError: null,
      copied: false,
      confirmResetOpen: false
    });
  });

  it('suppresses stale resolve and reject responses for handleFindBetterQuality across track switches', async () => {
    const h = createNowPlayingActionHarness(10);
    const req1 = deferred<undefined>();
    h.deps.requestUpgrade.mockReturnValueOnce(req1.promise);

    const p1 = h.handleFindBetterQuality();
    h.switchTrack(20);
    h.deps.announce.mockClear();

    req1.resolve(undefined);
    await p1;

    expect(h.deps.requestUpgrade).toHaveBeenCalledWith({ songId: 10 });
    expect(h.deps.loadEnrichmentDetail).not.toHaveBeenCalled();
    expect(h.state.loadedSongId).toBe(10); // not cleared for track 20
    expect(h.deps.announce).not.toHaveBeenCalled();

    // Rejection after track switch also produces no error or announcement.
    const req2 = deferred<undefined>();
    h.deps.requestUpgrade.mockReturnValueOnce(req2.promise);
    const p2 = h.handleFindBetterQuality();
    h.switchTrack(30);
    h.deps.announce.mockClear();

    req2.reject(new Error('slskd down'));
    await p2;

    expect(h.state.upgradeError).toBeNull();
    expect(h.state.upgradeRequesting).toBe(false);
    expect(h.deps.announce).not.toHaveBeenCalled();
  });

  it('suppresses stale resolve and reject responses for handleGradeNow across track switches', async () => {
    const h = createNowPlayingActionHarness(10);
    const g1 = deferred<undefined>();
    h.deps.gradeSong.mockReturnValueOnce(g1.promise);

    const p1 = h.handleGradeNow();
    h.switchTrack(20);
    h.deps.announce.mockClear();

    g1.resolve(undefined);
    await p1;

    expect(h.deps.gradeSong).toHaveBeenCalledWith(10);
    expect(h.deps.fetchSongQualityGrade).not.toHaveBeenCalled();
    expect(h.state.songQuality).toBeNull();
    expect(h.deps.toastError).not.toHaveBeenCalled();
    expect(h.deps.announce).not.toHaveBeenCalled();

    // Rejection after track switch does not set gradeError or toast on the new track.
    const g2 = deferred<undefined>();
    h.deps.gradeSong.mockReturnValueOnce(g2.promise);
    const p2 = h.handleGradeNow();
    h.switchTrack(30);
    h.deps.announce.mockClear();

    g2.reject(new Error('Grader timeout'));
    await p2;

    expect(h.state.gradeError).toBeNull();
    expect(h.state.gradeBusy).toBe(false);
    expect(h.deps.toastError).not.toHaveBeenCalled();
    expect(h.deps.announce).not.toHaveBeenCalled();
  });

  it('suppresses stale resolve and reject responses for handleResetEnrichment, handleEnrichNow, and handleCopyDossier', async () => {
    const h = createNowPlayingActionHarness(10);
    const resetDef = deferred<undefined>();
    const enrichDef = deferred<{ outcome: string }>();
    const copyDef = deferred<undefined>();
    h.deps.resetSongEnrichment.mockReturnValueOnce(resetDef.promise);
    h.deps.enrichSong.mockReturnValueOnce(enrichDef.promise);
    h.deps.copyQualitySongDossier.mockReturnValueOnce(copyDef.promise);

    const pReset = h.handleResetEnrichment();
    const pEnrich = h.handleEnrichNow();
    const pCopy = h.handleCopyDossier();

    h.switchTrack(20);
    h.deps.announce.mockClear();

    resetDef.resolve(undefined);
    enrichDef.resolve({ outcome: 'Updated' });
    copyDef.reject(new Error('Clipboard denied'));
    await Promise.all([pReset, pEnrich, pCopy]);

    expect(h.deps.resetSongEnrichment).toHaveBeenCalledWith(10);
    expect(h.deps.enrichSong).toHaveBeenCalledWith(10, true);
    expect(h.deps.copyQualitySongDossier).toHaveBeenCalledWith(10);
    expect(h.deps.onResetEnrichment).not.toHaveBeenCalled();
    expect(h.state.resetState).toBe('idle');
    expect(h.state.enrichState).toBe('idle');
    expect(h.state.copied).toBe(false);
    expect(h.deps.toastError).not.toHaveBeenCalled();
    expect(h.deps.announce).not.toHaveBeenCalled();
  });

  it('cancels pending copy, reset, and enrich timers on track change and unmount', async () => {
    const h = createNowPlayingActionHarness(10);
    h.deps.copyQualitySongDossier.mockResolvedValue(undefined);
    h.deps.resetSongEnrichment.mockResolvedValue(undefined);
    h.deps.enrichSong.mockResolvedValue({ outcome: 'Updated' });

    await h.handleCopyDossier();
    await h.handleResetEnrichment();
    await h.handleEnrichNow();
    expect(vi.getTimerCount()).toBe(3);

    h.switchTrack(20);
    expect(vi.getTimerCount()).toBe(0);

    // Trigger timers on track 20 and verify unmount clears them cleanly.
    await h.handleCopyDossier();
    await h.handleResetEnrichment();
    await h.handleEnrichNow();
    expect(vi.getTimerCount()).toBe(3);

    h.unmount();
    expect(vi.getTimerCount()).toBe(0);
  });

  it('surfaces visible toast and inline gradeError alongside liveAnnouncer when copy or grade fails', async () => {
    const h = createNowPlayingActionHarness(10);
    h.deps.copyQualitySongDossier.mockRejectedValueOnce(new Error('Clipboard blocked'));

    await h.handleCopyDossier();

    expect(h.deps.toastError).toHaveBeenCalledWith('Failed to copy dossier');
    expect(h.deps.announce).toHaveBeenCalledWith('Failed to copy dossier.', {
      politeness: 'assertive',
      channel: 'now-playing-copy'
    });

    h.deps.toastError.mockClear();
    h.deps.announce.mockClear();
    h.deps.gradeSong.mockRejectedValueOnce(new Error('AI grader unavailable'));

    await h.handleGradeNow();

    expect(h.state.gradeError).toBe('AI grader unavailable');
    expect(h.state.gradeBusy).toBe(false);
    expect(h.deps.toastError).toHaveBeenCalledWith('AI grader unavailable');
    expect(h.deps.announce).toHaveBeenCalledWith('Failed to grade track.', {
      politeness: 'assertive',
      channel: 'now-playing-grade'
    });

    // Also verify failure on fetchSongQualityGrade (second await).
    h.deps.toastError.mockClear();
    h.deps.announce.mockClear();
    h.deps.gradeSong.mockResolvedValueOnce(undefined);
    h.deps.fetchSongQualityGrade.mockRejectedValueOnce(new Error('Grade fetch failed'));

    await h.handleGradeNow();

    expect(h.state.gradeError).toBe('Grade fetch failed');
    expect(h.state.gradeBusy).toBe(false);
    expect(h.deps.toastError).toHaveBeenCalledWith('Grade fetch failed');
    expect(h.deps.announce).toHaveBeenCalledWith('Failed to grade track.', {
      politeness: 'assertive',
      channel: 'now-playing-grade'
    });
  });
});

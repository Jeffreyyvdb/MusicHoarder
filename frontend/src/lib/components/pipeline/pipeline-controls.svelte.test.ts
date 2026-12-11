import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  JOB_CONFIRM_COPY,
  pipelineOverlay,
  type StageKey
} from '#lib/stores/pipeline-overlay.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  createPipelineConfirm,
  usePipelineStateAnnouncements
} from './pipeline-controls.svelte.ts';

describe('createPipelineConfirm', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('calls cancelRunning directly when stop does not need confirmation', () => {
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(false);
    const cancelSpy = vi.spyOn(pipelineOverlay, 'cancelRunning').mockResolvedValue();

    const confirm = createPipelineConfirm();
    confirm.requestStop();

    expect(confirm.open).toBe(false);
    expect(cancelSpy).toHaveBeenCalledTimes(1);
  });

  it('opens confirmation dialog for stop when needed and closes before cancelling', () => {
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(true);
    let openDuringCancel: boolean | null = null;
    const cancelSpy = vi.spyOn(pipelineOverlay, 'cancelRunning').mockImplementation(async () => {
      openDuringCancel = confirm.open;
    });

    const confirm = createPipelineConfirm();
    confirm.requestStop();

    expect(confirm.open).toBe(true);
    expect(confirm.kind).toBe('stop');
    expect(confirm.copy).toEqual(JOB_CONFIRM_COPY.stop);
    expect(cancelSpy).not.toHaveBeenCalled();

    confirm.confirmAction();

    expect(confirm.open).toBe(false);
    expect(openDuringCancel).toBe(false);
    expect(cancelSpy).toHaveBeenCalledTimes(1);
  });

  it('toggles non-build stages and paused build directly without confirmation', () => {
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(true);
    const pausedByStage: Record<StageKey, boolean> = {
      scan: false,
      fingerprint: true,
      enrich: false,
      build: true
    };
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockImplementation((key) => pausedByStage[key]);
    const setPausedSpy = vi.spyOn(pipelineOverlay, 'setStagePaused').mockResolvedValue();

    const confirm = createPipelineConfirm();

    confirm.togglePause('scan');
    expect(setPausedSpy).toHaveBeenNthCalledWith(1, 'scan', true);

    confirm.togglePause('fingerprint');
    expect(setPausedSpy).toHaveBeenNthCalledWith(2, 'fingerprint', false);

    // Resuming a paused build never needs confirmation.
    confirm.togglePause('build');
    expect(setPausedSpy).toHaveBeenNthCalledWith(3, 'build', false);
    expect(confirm.open).toBe(false);
  });

  it('pauses build directly when pause-build does not need confirmation', () => {
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockReturnValue(false);
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(false);
    const setPausedSpy = vi.spyOn(pipelineOverlay, 'setStagePaused').mockResolvedValue();

    const confirm = createPipelineConfirm();
    confirm.togglePause('build');

    expect(confirm.open).toBe(false);
    expect(setPausedSpy).toHaveBeenCalledWith('build', true);
  });

  it('opens confirmation dialog for pausing a running build and closes before pausing', () => {
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockReturnValue(false);
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(true);
    let openDuringPause: boolean | null = null;
    const setPausedSpy = vi
      .spyOn(pipelineOverlay, 'setStagePaused')
      .mockImplementation(async () => {
        openDuringPause = confirm.open;
      });

    const confirm = createPipelineConfirm();
    confirm.togglePause('build');

    expect(confirm.open).toBe(true);
    expect(confirm.kind).toBe('pause-build');
    expect(confirm.copy).toEqual(JOB_CONFIRM_COPY['pause-build']);
    expect(setPausedSpy).not.toHaveBeenCalled();

    confirm.confirmAction();

    expect(confirm.open).toBe(false);
    expect(openDuringPause).toBe(false);
    expect(setPausedSpy).toHaveBeenCalledWith('build', true);
  });

  it('isolates dialog open and kind state across two controller instances', () => {
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockReturnValue(false);
    vi.spyOn(pipelineOverlay, 'needsConfirm').mockReturnValue(true);

    const drawerConfirm = createPipelineConfirm();
    const pageConfirm = createPipelineConfirm();

    drawerConfirm.requestStop();

    expect(drawerConfirm.open).toBe(true);
    expect(drawerConfirm.kind).toBe('stop');
    expect(pageConfirm.open).toBe(false);

    pageConfirm.togglePause('build');

    expect(pageConfirm.open).toBe(true);
    expect(pageConfirm.kind).toBe('pause-build');
    expect(pageConfirm.copy).toEqual(JOB_CONFIRM_COPY['pause-build']);
    expect(drawerConfirm.open).toBe(true);
    expect(drawerConfirm.kind).toBe('stop');
    expect(drawerConfirm.copy).toEqual(JOB_CONFIRM_COPY.stop);

    drawerConfirm.open = false;
    expect(drawerConfirm.open).toBe(false);
    expect(pageConfirm.open).toBe(true);
  });
});

describe('usePipelineStateAnnouncements', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
    vi.useRealTimers();
  });

  it('announces coarse state transitions on pipeline-status with a 1000ms throttle', () => {
    const stages = $state<Record<StageKey, { running: boolean; paused: boolean }>>({
      scan: { running: false, paused: false },
      fingerprint: { running: false, paused: false },
      enrich: { running: false, paused: false },
      build: { running: false, paused: false }
    });
    vi.spyOn(pipelineOverlay, 'isStageRunning').mockImplementation((key) => stages[key].running);
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockImplementation((key) => stages[key].paused);
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');

    const cleanup = $effect.root(() => {
      usePipelineStateAnnouncements();
    });

    flushSync();
    expect(announceSpy).not.toHaveBeenCalled();

    // idle -> running
    stages.scan.running = true;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('Import pipeline running.', {
      politeness: 'polite',
      channel: 'pipeline-status',
      throttleMs: 1000
    });
    expect(liveAnnouncer.politeMessage).toBe('Import pipeline running.');

    // Within 1000ms throttle window, liveAnnouncer drops rapid follow-ups.
    vi.advanceTimersByTime(400);
    stages.scan.paused = true;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Import pipeline paused.', {
      politeness: 'polite',
      channel: 'pipeline-status',
      throttleMs: 1000
    });
    expect(liveAnnouncer.politeMessage).toBe('Import pipeline running.');

    // After the 1000ms window elapses, the next transition is accepted.
    vi.advanceTimersByTime(600);
    stages.scan.running = false;
    stages.scan.paused = false;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(3);
    expect(announceSpy).toHaveBeenLastCalledWith('Import pipeline idle.', {
      politeness: 'polite',
      channel: 'pipeline-status',
      throttleMs: 1000
    });
    expect(liveAnnouncer.politeMessage).toBe('Import pipeline idle.');

    cleanup();
  });

  it('coalesces simultaneous announcements when two surfaces are mounted', () => {
    const stages = $state<Record<StageKey, { running: boolean; paused: boolean }>>({
      scan: { running: true, paused: false },
      fingerprint: { running: false, paused: false },
      enrich: { running: false, paused: false },
      build: { running: false, paused: false }
    });
    vi.spyOn(pipelineOverlay, 'isStageRunning').mockImplementation((key) => stages[key].running);
    vi.spyOn(pipelineOverlay, 'isStagePaused').mockImplementation((key) => stages[key].paused);
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');

    const cleanup = $effect.root(() => {
      usePipelineStateAnnouncements();
      usePipelineStateAnnouncements();
    });

    flushSync();
    expect(announceSpy).not.toHaveBeenCalled();

    // running -> idle (completed): both effects fire, but liveAnnouncer accepts only the first.
    stages.scan.running = false;
    flushSync();

    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy.mock.results.map((r) => r.value)).toEqual([true, false]);
    expect(liveAnnouncer.politeMessage).toBe('Import pipeline completed.');

    cleanup();
  });
});

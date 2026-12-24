import { describe, expect, it, vi } from 'vitest';
import type {
  FailedEnrichmentItem,
  QuarantinedBuildItem,
  StuckItemsResponse,
  UpdateSongMetadataResponse
} from '#lib/api-client.ts';
import {
  createPipelineErrorsController,
  type PipelineErrorsState
} from './pipeline-errors-controller.ts';

function makeFailedItem(overrides: Partial<FailedEnrichmentItem> = {}): FailedEnrichmentItem {
  return {
    id: 101,
    title: 'Midnight Telemetry (Extended)',
    artist: 'Kiasmos',
    album: 'II',
    fileName: '04 Midnight Telemetry.flac',
    hasCoverArt: true,
    enrichmentError: 'No match found on MusicBrainz or Discogs',
    lastAttemptedAtUtc: '2026-12-20T00:00:00Z',
    ...overrides
  };
}

function makeQuarantinedItem(overrides: Partial<QuarantinedBuildItem> = {}): QuarantinedBuildItem {
  return {
    id: 202,
    title: 'Tape Loop No. 9',
    artist: 'Ryuichi Sakamoto',
    album: '12',
    fileName: '09 Tape Loop.flac',
    hasCoverArt: true,
    libraryBuildError: 'Tag write failed',
    libraryBuildAttempts: 3,
    lastAttemptedAtUtc: '2026-12-20T00:00:00Z',
    ...overrides
  };
}

function makeMetadataResponse(id: number): UpdateSongMetadataResponse {
  return {
    id,
    fileName: 'updated.flac',
    title: 'Updated Title',
    artist: 'Updated Artist',
    albumArtist: 'Updated Artist',
    album: 'Updated Album',
    year: 2024,
    trackNumber: 1,
    discNumber: 1,
    genre: 'Electronic',
    enrichmentStatus: 2,
    libraryBuildStatus: 0,
    isManuallyApproved: true,
    hasCoverArt: true,
    coverVersion: 'v2'
  };
}

function createHarness(initial?: Partial<PipelineErrorsState>) {
  const state: PipelineErrorsState = {
    failedEnrichment: [],
    quarantined: [],
    loading: false,
    loadError: null,
    retryingAll: false,
    rebuildingAll: false,
    busyFailedIds: new Set(),
    busyQuarantinedIds: new Set(),
    editTarget: null,
    editOpen: false,
    ...initial
  };

  const loadingHistory: boolean[] = [];
  const fetchStuckItems = vi.fn<() => Promise<StuckItemsResponse>>();
  const resetSongEnrichment = vi.fn<(songId: number, force?: boolean) => Promise<unknown>>();
  const resetEnrichmentBatch = vi.fn();
  const rebuildQuarantined = vi.fn();
  const toast = {
    success: vi.fn(),
    error: vi.fn()
  };

  const controller = createPipelineErrorsController({
    getState: () => state,
    setFailedEnrichment: (items) => {
      state.failedEnrichment = items;
    },
    setQuarantined: (items) => {
      state.quarantined = items;
    },
    setLoading: (next) => {
      loadingHistory.push(next);
      state.loading = next;
    },
    setLoadError: (next) => {
      state.loadError = next;
    },
    setRetryingAll: (next) => {
      state.retryingAll = next;
    },
    setRebuildingAll: (next) => {
      state.rebuildingAll = next;
    },
    setBusyFailedIds: (ids) => {
      state.busyFailedIds = ids;
    },
    setBusyQuarantinedIds: (ids) => {
      state.busyQuarantinedIds = ids;
    },
    setEditTarget: (target) => {
      state.editTarget = target;
    },
    setEditOpen: (open) => {
      state.editOpen = open;
    },
    fetchStuckItems,
    resetSongEnrichment,
    resetEnrichmentBatch,
    rebuildQuarantined,
    toast
  });

  return {
    state,
    loadingHistory,
    controller,
    fetchStuckItems,
    resetSongEnrichment,
    resetEnrichmentBatch,
    rebuildQuarantined,
    toast
  };
}

describe('createPipelineErrorsController', () => {
  it('removes a saved track from failedEnrichment and triggers a silent refresh', async () => {
    const failedA = makeFailedItem({ id: 101 });
    const failedB = makeFailedItem({ id: 102, title: 'Solstice in Oslo' });
    const { state, loadingHistory, controller, fetchStuckItems } = createHarness({
      failedEnrichment: [failedA, failedB],
      quarantined: [makeQuarantinedItem({ id: 202 })]
    });

    fetchStuckItems.mockResolvedValueOnce({
      failedEnrichment: [failedB],
      quarantined: [makeQuarantinedItem({ id: 202 })]
    });

    controller.handleTrackSaved({ metadata: makeMetadataResponse(101) });

    // Removed optimistically right away
    expect(state.failedEnrichment.map((x) => x.id)).toEqual([102]);
    expect(state.loading).toBe(false);

    await vi.waitFor(() => {
      expect(fetchStuckItems).toHaveBeenCalledTimes(1);
    });
    expect(loadingHistory).toEqual([]);
    expect(state.loadError).toBeNull();
  });

  it('removes a saved track from quarantined and ignores cover-only saves', async () => {
    const quarantinedA = makeQuarantinedItem({ id: 202 });
    const quarantinedB = makeQuarantinedItem({ id: 203, title: 'Sub-Zero Resonance' });
    const { state, controller, fetchStuckItems } = createHarness({
      quarantined: [quarantinedA, quarantinedB]
    });

    controller.handleTrackSaved({
      cover: { id: 202, hasCoverArt: true, coverVersion: 'v2', contentType: 'image/jpeg' }
    });
    expect(state.quarantined.map((x) => x.id)).toEqual([202, 203]);
    expect(fetchStuckItems).not.toHaveBeenCalled();

    fetchStuckItems.mockResolvedValueOnce({
      failedEnrichment: [],
      quarantined: [quarantinedB]
    });

    controller.handleTrackSaved({ metadata: makeMetadataResponse(202) });

    expect(state.quarantined.map((x) => x.id)).toEqual([203]);
    await vi.waitFor(() => {
      expect(fetchStuckItems).toHaveBeenCalledTimes(1);
    });
  });

  it('performs a silent refresh on handleRetryAllFailed and preserves visible rows when refresh fails', async () => {
    const failed = makeFailedItem({ id: 101 });
    const quarantined = makeQuarantinedItem({ id: 202 });
    const { state, loadingHistory, controller, resetEnrichmentBatch, fetchStuckItems, toast } =
      createHarness({
        failedEnrichment: [failed],
        quarantined: [quarantined]
      });

    resetEnrichmentBatch.mockResolvedValueOnce({ resetCount: 1 });
    fetchStuckItems.mockRejectedValueOnce(new Error('Gateway timeout'));

    await controller.handleRetryAllFailed();

    expect(resetEnrichmentBatch).toHaveBeenCalledWith('failed', true);
    expect(fetchStuckItems).toHaveBeenCalledTimes(1);
    expect(loadingHistory).toEqual([]);
    expect(state.loading).toBe(false);
    expect(state.loadError).toBeNull();
    expect(state.failedEnrichment).toEqual([failed]);
    expect(state.quarantined).toEqual([quarantined]);
    expect(toast.error).toHaveBeenCalledWith('Failed to refresh pipeline errors', {
      description: 'Gateway timeout'
    });
  });

  it('performs a silent refresh on handleRebuildAllQuarantined and preserves visible rows when refresh fails', async () => {
    const failed = makeFailedItem({ id: 101 });
    const quarantined = makeQuarantinedItem({ id: 202 });
    const { state, loadingHistory, controller, rebuildQuarantined, fetchStuckItems, toast } =
      createHarness({
        failedEnrichment: [failed],
        quarantined: [quarantined]
      });

    rebuildQuarantined.mockResolvedValueOnce({ reset: 1, jobId: 'job-1' });
    fetchStuckItems.mockRejectedValueOnce(new Error('Network offline'));

    await controller.handleRebuildAllQuarantined();

    expect(rebuildQuarantined).toHaveBeenCalledWith();
    expect(fetchStuckItems).toHaveBeenCalledTimes(1);
    expect(loadingHistory).toEqual([]);
    expect(state.loading).toBe(false);
    expect(state.loadError).toBeNull();
    expect(state.failedEnrichment).toEqual([failed]);
    expect(state.quarantined).toEqual([quarantined]);
    expect(toast.error).toHaveBeenCalledWith('Failed to refresh pipeline errors', {
      description: 'Network offline'
    });
  });

  it('sets loading and loadError on non-silent load failure', async () => {
    const { state, loadingHistory, controller, fetchStuckItems, toast } = createHarness();
    fetchStuckItems.mockRejectedValueOnce(new Error('Server unavailable'));

    await controller.load();

    expect(loadingHistory).toEqual([true, false]);
    expect(state.loading).toBe(false);
    expect(state.loadError).toBe('Server unavailable');
    expect(toast.error).not.toHaveBeenCalled();
  });
});

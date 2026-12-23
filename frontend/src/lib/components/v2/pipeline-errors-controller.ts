import type {
  FailedEnrichmentItem,
  QuarantinedBuildItem,
  RebuildQuarantinedResponse,
  ResetEnrichmentBatchResponse,
  StuckItemsResponse,
  UpdateSongMetadataResponse,
  UploadSongCoverResponse
} from '#lib/api-client.ts';
import { runMutation } from '#lib/ui-feedback.ts';

export type EditableErrorItem = Pick<
  FailedEnrichmentItem | QuarantinedBuildItem,
  'id' | 'title' | 'artist' | 'album' | 'fileName'
>;

export type LoadPipelineErrorsOptions = {
  silent?: boolean;
};

export type TrackSavedResult = {
  metadata?: UpdateSongMetadataResponse;
  cover?: UploadSongCoverResponse;
};

export interface PipelineErrorsState {
  failedEnrichment: FailedEnrichmentItem[];
  quarantined: QuarantinedBuildItem[];
  loading: boolean;
  loadError: string | null;
  retryingAll: boolean;
  rebuildingAll: boolean;
  busyFailedIds: Set<number>;
  busyQuarantinedIds: Set<number>;
  editTarget: EditableErrorItem | null;
  editOpen: boolean;
}

export interface PipelineErrorsControllerDeps {
  getState: () => PipelineErrorsState;
  setFailedEnrichment: (items: FailedEnrichmentItem[]) => void;
  setQuarantined: (items: QuarantinedBuildItem[]) => void;
  setLoading: (loading: boolean) => void;
  setLoadError: (error: string | null) => void;
  setRetryingAll: (retrying: boolean) => void;
  setRebuildingAll: (rebuilding: boolean) => void;
  setBusyFailedIds: (ids: Set<number>) => void;
  setBusyQuarantinedIds: (ids: Set<number>) => void;
  setEditTarget: (target: EditableErrorItem | null) => void;
  setEditOpen: (open: boolean) => void;
  fetchStuckItems: () => Promise<StuckItemsResponse>;
  resetSongEnrichment: (songId: number, force?: boolean) => Promise<unknown>;
  resetEnrichmentBatch: (
    target: 'all' | 'failed' | 'matched' | 'needs-review',
    restoreOriginalMetadata?: boolean
  ) => Promise<ResetEnrichmentBatchResponse>;
  rebuildQuarantined: (songIds?: number[]) => Promise<RebuildQuarantinedResponse>;
  toast: {
    success: (message: string, data?: { description?: string }) => unknown;
    error: (message: string, data?: { description?: string }) => unknown;
  };
}

export function createPipelineErrorsController(deps: PipelineErrorsControllerDeps) {
  async function load(options?: LoadPipelineErrorsOptions) {
    const silent = options?.silent ?? false;
    if (!silent) {
      deps.setLoading(true);
      deps.setLoadError(null);
    }
    try {
      const res = await deps.fetchStuckItems();
      deps.setFailedEnrichment(res.failedEnrichment ?? []);
      deps.setQuarantined(res.quarantined ?? []);
      if (silent) {
        deps.setLoadError(null);
      }
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Failed to load pipeline errors.';
      if (silent) {
        deps.toast.error('Failed to refresh pipeline errors', { description: message });
      } else {
        deps.setLoadError(message);
      }
    } finally {
      if (!silent) {
        deps.setLoading(false);
      }
    }
  }

  async function handleRetrySingle(item: FailedEnrichmentItem) {
    deps.setBusyFailedIds(new Set([...deps.getState().busyFailedIds, item.id]));
    try {
      await runMutation(() => deps.resetSongEnrichment(item.id, true), {
        fallbackError: `Failed to retry “${item.title}”`,
        onSuccess: () => {
          deps.toast.success(`Re-queued “${item.title}” for enrichment`);
          deps.setFailedEnrichment(
            deps.getState().failedEnrichment.filter((x) => x.id !== item.id)
          );
        }
      });
    } finally {
      const next = new Set(deps.getState().busyFailedIds);
      next.delete(item.id);
      deps.setBusyFailedIds(next);
    }
  }

  async function handleRetryAllFailed() {
    if (deps.getState().failedEnrichment.length === 0) return;
    deps.setRetryingAll(true);
    try {
      await runMutation(() => deps.resetEnrichmentBatch('failed', true), {
        fallbackError: 'Failed to retry failed tracks',
        onSuccess: async (r) => {
          deps.toast.success(
            r.resetCount > 0
              ? `Re-queued ${r.resetCount} failed track${r.resetCount === 1 ? '' : 's'} for enrichment`
              : 'No failed tracks to retry'
          );
          await load({ silent: true });
        }
      });
    } finally {
      deps.setRetryingAll(false);
    }
  }

  async function handleRebuildSingle(item: QuarantinedBuildItem) {
    deps.setBusyQuarantinedIds(new Set([...deps.getState().busyQuarantinedIds, item.id]));
    try {
      await runMutation(() => deps.rebuildQuarantined([item.id]), {
        fallbackError: `Failed to rebuild “${item.title}”`,
        onSuccess: () => {
          deps.toast.success(`Re-queued “${item.title}” for library build`);
          deps.setQuarantined(deps.getState().quarantined.filter((x) => x.id !== item.id));
        }
      });
    } finally {
      const next = new Set(deps.getState().busyQuarantinedIds);
      next.delete(item.id);
      deps.setBusyQuarantinedIds(next);
    }
  }

  async function handleRebuildAllQuarantined() {
    if (deps.getState().quarantined.length === 0) return;
    deps.setRebuildingAll(true);
    try {
      await runMutation(() => deps.rebuildQuarantined(), {
        fallbackError: 'Failed to rebuild quarantined tracks',
        onSuccess: async (r) => {
          deps.toast.success(
            r.reset > 0
              ? `Re-queued ${r.reset} quarantined track${r.reset === 1 ? '' : 's'} and started build`
              : 'No quarantined tracks to rebuild'
          );
          await load({ silent: true });
        }
      });
    } finally {
      deps.setRebuildingAll(false);
    }
  }

  function openEditTags(item: EditableErrorItem) {
    deps.setEditTarget({
      id: item.id,
      title: item.title,
      artist: item.artist,
      album: item.album,
      fileName: item.fileName
    });
    deps.setEditOpen(true);
  }

  function handleTrackSaved(result: TrackSavedResult) {
    const metaUpdate = result.metadata;
    if (metaUpdate == null) return;
    const state = deps.getState();
    deps.setFailedEnrichment(state.failedEnrichment.filter((x) => x.id !== metaUpdate.id));
    deps.setQuarantined(state.quarantined.filter((x) => x.id !== metaUpdate.id));
    void load({ silent: true });
  }

  return {
    load,
    handleRetrySingle,
    handleRetryAllFailed,
    handleRebuildSingle,
    handleRebuildAllQuarantined,
    openEditTags,
    handleTrackSaved
  };
}

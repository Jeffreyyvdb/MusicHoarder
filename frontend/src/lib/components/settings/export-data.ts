import type { DataExport } from '#lib/data-export.ts';

export type ReadyExport = Extract<DataExport, { kind: 'ready' }>;

export type ExportStatus = {
  tone: 'success' | 'error';
  message: string;
};

export type ExportDataSnapshot = {
  busy: boolean;
  ready: ReadyExport | null;
  status: ExportStatus | null;
};

export interface ExportDataDeps {
  exportMyData: () => Promise<DataExport>;
  notifySuccess: (message: string) => void;
  notifyError: (message: string) => void;
  onChange: (snapshot: ExportDataSnapshot) => void;
}

const FALLBACK_ERROR_MESSAGE = 'Could not export your data.';

function errorMessage(err: unknown): string {
  return err instanceof Error && err.message.trim().length > 0
    ? err.message
    : FALLBACK_ERROR_MESSAGE;
}

export function readyStatus(filename: string): ExportStatus {
  return { tone: 'success', message: `Export ready to save (${filename})` };
}

export function createExportDataController(
  deps: ExportDataDeps,
  initial: Partial<ExportDataSnapshot> = {}
) {
  let state: ExportDataSnapshot = {
    busy: initial.busy ?? false,
    ready: initial.ready ?? null,
    status: initial.status ?? null
  };

  function update(patch: Partial<ExportDataSnapshot>) {
    state = { ...state, ...patch };
    deps.onChange(state);
  }

  async function start() {
    if (state.busy) return;
    update({ busy: true, status: null });
    try {
      const result = await deps.exportMyData();
      if (result.kind === 'ready') {
        update({ ready: result, status: readyStatus(result.filename) });
        deps.notifySuccess('Export ready to save');
      } else {
        update({
          ready: null,
          status: { tone: 'success', message: `Export downloaded (${result.filename})` }
        });
        deps.notifySuccess('Export downloaded');
      }
    } catch (err) {
      const message = errorMessage(err);
      update({ status: { tone: 'error', message } });
      deps.notifyError(message);
    } finally {
      update({ busy: false });
    }
  }

  async function saveReady() {
    const file = state.ready;
    if (state.busy || !file) return;
    update({
      busy: true,
      status: state.status?.tone === 'error' ? readyStatus(file.filename) : state.status
    });
    try {
      const outcome = await file.share();
      if (outcome === 'shared') {
        update({
          ready: null,
          status: { tone: 'success', message: `Export saved (${file.filename})` }
        });
        deps.notifySuccess('Export saved');
      } else {
        update({ status: readyStatus(file.filename) });
      }
    } catch (err) {
      const message = errorMessage(err);
      update({ status: { tone: 'error', message } });
      deps.notifyError(message);
    } finally {
      update({ busy: false });
    }
  }

  function discardReady() {
    if (state.busy) return;
    update({ ready: null, status: null });
  }

  return {
    getSnapshot: () => state,
    start,
    saveReady,
    discardReady
  };
}

import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ExportDataCard from '#lib/components/settings/ExportDataCard.svelte';
import {
  createExportDataController,
  type ExportDataSnapshot
} from '#lib/components/settings/export-data.ts';
import { exportMyData, type DataExport } from '#lib/data-export.ts';

afterEach(() => vi.unstubAllGlobals());

describe('ExportDataCard rendering', () => {
  it('preserves demo account behavior with a disabled row and demo footer', () => {
    const { body } = render(ExportDataCard, { props: { demo: true } });

    expect(body).toContain('Your data');
    expect(body).toContain('Not available in the demo');
    expect(body).toContain('shares this demo account');
    expect(body).not.toContain('Export your data');
  });

  it('renders idle Export your data row with no inline status', () => {
    const { body } = render(ExportDataCard, { props: { demo: false } });

    expect(body).toContain('Export your data');
    expect(body).not.toContain('Preparing your data…');
    expect(body).not.toContain('Save the file…');
    expect(body).not.toContain('Discard prepared file');
    expect(body).not.toContain('role="status"');
    expect(body).not.toContain('role="alert"');
  });

  it('keeps the row focusable with aria-busy and aria-disabled while preparing data', () => {
    const { body } = render(ExportDataCard, {
      props: { demo: false, initialState: { busy: true } }
    });

    expect(body).toContain('Preparing your data…');
    expect(body).toContain('aria-busy="true"');
    expect(body).toContain('aria-disabled="true"');
    expect(body).not.toMatch(/<button\b[^>]*\sdisabled(?=[=\s>])/);
  });

  it('renders Save the file…, Discard prepared file, and a polite status line when ready', () => {
    const { body } = render(ExportDataCard, {
      props: {
        demo: false,
        initialState: {
          ready: {
            kind: 'ready',
            filename: 'musichoarder-2026-12-25.json',
            share: async () => 'shared' as const
          },
          status: {
            tone: 'success',
            message: 'Export ready to save (musichoarder-2026-12-25.json)'
          }
        }
      }
    });

    expect(body).toContain('Save the file…');
    expect(body).toContain('Discard prepared file');
    expect(body).toContain('role="status"');
    expect(body).toContain('Export ready to save (musichoarder-2026-12-25.json)');
  });

  it('renders an assertive destructive StatusLine on error', () => {
    const { body } = render(ExportDataCard, {
      props: {
        demo: false,
        initialState: {
          status: {
            tone: 'error',
            message: 'Please sign in to continue.'
          }
        }
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('text-destructive-text');
    expect(body).toContain('Please sign in to continue.');
  });
});

describe('ExportDataCard controller behavior', () => {
  function setup(exportImpl: () => Promise<DataExport>) {
    const snapshots: ExportDataSnapshot[] = [];
    const notifySuccess = vi.fn();
    const notifyError = vi.fn();
    const controller = createExportDataController({
      exportMyData: exportImpl,
      notifySuccess,
      notifyError,
      onChange: (snapshot) => snapshots.push(snapshot)
    });
    return { controller, snapshots, notifySuccess, notifyError };
  }

  it('announces web export completion with filename and clears prior status when starting again', async () => {
    const exportImpl = vi
      .fn<() => Promise<DataExport>>()
      .mockResolvedValue({ kind: 'saved', filename: 'musichoarder-2026-12-25.json' });
    const { controller, snapshots, notifySuccess, notifyError } = setup(exportImpl);

    await controller.start();

    expect(snapshots[0]).toMatchObject({ busy: true, status: null });
    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: null,
      status: { tone: 'success', message: 'Export downloaded (musichoarder-2026-12-25.json)' }
    });
    expect(notifySuccess).toHaveBeenCalledWith('Export downloaded');
    expect(notifyError).not.toHaveBeenCalled();

    // Starting a new export clears prior status while in flight.
    let resolveNext!: (value: DataExport) => void;
    exportImpl.mockReturnValueOnce(
      new Promise<DataExport>((resolve) => {
        resolveNext = resolve;
      })
    );
    const pending = controller.start();
    expect(controller.getSnapshot()).toMatchObject({ busy: true, status: null });
    resolveNext({ kind: 'saved', filename: 'musichoarder-2026-12-26.json' });
    await pending;
    expect(controller.getSnapshot().status).toEqual({
      tone: 'success',
      message: 'Export downloaded (musichoarder-2026-12-26.json)'
    });
  });

  it.each([
    { status: 401, body: '{"error":"unauthenticated"}', expected: 'Please sign in to continue.' },
    {
      status: 403,
      body: '{"error":"user_unavailable","message":"Account disabled."}',
      expected: 'Account disabled.'
    },
    {
      status: 500,
      body: '{"message":"Internal export error."}',
      expected: 'Internal export error.'
    },
    {
      status: 503,
      body: '',
      expected: 'The server is temporarily unavailable. Try again in a moment.'
    }
  ])(
    'surfaces inline error and error toast on simulated web HTTP $status without downloading',
    async ({ status, body, expected }) => {
      const createObjectURL = vi.fn();
      vi.stubGlobal('URL', { createObjectURL, revokeObjectURL: vi.fn() });
      vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(body, { status })));

      const { controller, notifyError, notifySuccess } = setup(exportMyData);
      await controller.start();

      expect(controller.getSnapshot()).toEqual({
        busy: false,
        ready: null,
        status: { tone: 'error', message: expected }
      });
      expect(notifyError).toHaveBeenCalledWith(expected);
      expect(notifySuccess).not.toHaveBeenCalled();
      expect(createObjectURL).not.toHaveBeenCalled();
    }
  );

  it('notifies readiness on native, keeps ready on cancel, resets on shared, and supports discard', async () => {
    const share = vi
      .fn<() => Promise<'shared' | 'cancelled'>>()
      .mockResolvedValueOnce('cancelled')
      .mockResolvedValueOnce('shared');
    const readyResult: DataExport = {
      kind: 'ready',
      filename: 'musichoarder-2026-12-25.json',
      share
    };
    const { controller, notifySuccess, notifyError } = setup(async () => readyResult);

    await controller.start();
    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: readyResult,
      status: { tone: 'success', message: 'Export ready to save (musichoarder-2026-12-25.json)' }
    });
    expect(notifySuccess).toHaveBeenCalledWith('Export ready to save');

    // Dismissing the share sheet keeps ready intact.
    await controller.saveReady();
    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: readyResult,
      status: { tone: 'success', message: 'Export ready to save (musichoarder-2026-12-25.json)' }
    });
    expect(notifySuccess).toHaveBeenCalledTimes(1);
    expect(notifyError).not.toHaveBeenCalled();

    // Completing the share resets ready to null and announces completion.
    await controller.saveReady();
    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: null,
      status: { tone: 'success', message: 'Export saved (musichoarder-2026-12-25.json)' }
    });
    expect(notifySuccess).toHaveBeenCalledWith('Export saved');

    // Preparing again and discarding clears ready and status.
    await controller.start();
    expect(controller.getSnapshot().ready).toBe(readyResult);
    controller.discardReady();
    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: null,
      status: null
    });
  });

  it('surfaces share errors inline and via toast while keeping the prepared file available', async () => {
    const readyResult: DataExport = {
      kind: 'ready',
      filename: 'musichoarder-2026-12-25.json',
      share: async () => {
        throw new Error('Could not open share sheet.');
      }
    };
    const { controller, notifyError } = setup(async () => readyResult);

    await controller.start();
    await controller.saveReady();

    expect(controller.getSnapshot()).toEqual({
      busy: false,
      ready: readyResult,
      status: { tone: 'error', message: 'Could not open share sheet.' }
    });
    expect(notifyError).toHaveBeenCalledWith('Could not open share sheet.');
  });
});

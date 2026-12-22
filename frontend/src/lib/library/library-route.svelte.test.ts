import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { EmptyLibraryAudience } from '#lib/library/empty-library-actions.ts';
import { overviewFilterEmptyState } from '#lib/library/overview-filters.ts';

type ScanResult = { ok: true } | { ok: false; message: string };

const mocks = vi.hoisted(() => ({
  getUser: (() => null) as () => EmptyLibraryAudience,
  triggerEnrichmentScan: vi.fn<() => Promise<ScanResult>>(),
  setPipelineOpen: vi.fn<(open: boolean) => void>(),
  openAddLinkDialog: vi.fn<() => void>(),
  toastError: vi.fn<(message: string) => void>()
}));

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));

vi.mock('$app/navigation', () => ({
  afterNavigate: vi.fn(),
  goto: vi.fn(),
  replaceState: vi.fn()
}));

vi.mock('$app/state', () => ({
  page: {
    get data() {
      return { user: mocks.getUser() };
    }
  }
}));

vi.mock('svelte-sonner', () => ({
  toast: {
    error: mocks.toastError
  }
}));

vi.mock('#lib/api-client.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api-client.ts')>();
  return {
    ...actual,
    triggerEnrichmentScan: mocks.triggerEnrichmentScan
  };
});

vi.mock('#lib/stores/pipeline-overlay.svelte.ts', () => ({
  pipelineOverlay: {
    setOpen: mocks.setPipelineOpen
  }
}));

vi.mock('#lib/stores/add-link-dialog.svelte.ts', () => ({
  addLinkDialog: {
    open: mocks.openAddLinkDialog
  }
}));

import { createEmptyLibraryController } from './library-route.svelte.ts';

const ADMIN: EmptyLibraryAudience = {
  role: 'Admin',
  isAdmin: true,
  capabilities: ['DownloadMusic']
};

const REQUESTER: EmptyLibraryAudience = {
  role: 'Member',
  isAdmin: false,
  capabilities: ['DownloadMusic']
};

const MEMBER: EmptyLibraryAudience = {
  role: 'Member',
  isAdmin: false,
  capabilities: []
};

const DEMO: EmptyLibraryAudience = {
  role: 'Demo',
  isAdmin: false,
  capabilities: []
};

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((_resolve, _reject) => {
    resolve = _resolve;
    reject = _reject;
  });
  return { promise, resolve, reject };
}

describe('createEmptyLibraryController', () => {
  let currentUser: EmptyLibraryAudience = ADMIN;

  beforeEach(() => {
    currentUser = ADMIN;
    mocks.getUser = () => currentUser;
    mocks.triggerEnrichmentScan.mockReset();
    mocks.setPipelineOpen.mockReset();
    mocks.openAddLinkDialog.mockReset();
    mocks.toastError.mockReset();
  });

  it('generates overview empty-state copy and wires Add from link for admins', () => {
    const controller = createEmptyLibraryController('overview');

    expect(controller.scanning).toBe(false);
    expect(controller.handlers.scanning).toBe(false);
    expect(controller.copy.title).toBe('Your library is empty');
    expect(controller.copy.action.label).toBe('Scan library');
    expect(controller.copy.action.disabled).toBe(false);

    const addFromLink = controller.copy.secondaryActions.find((a) => a.label === 'Add from link');
    expect(addFromLink?.onclick).toBeDefined();
    addFromLink?.onclick?.();
    expect(mocks.openAddLinkDialog).toHaveBeenCalledTimes(1);
  });

  it('updates handlers.scanning reactively while a scan is in flight and guards concurrent scans', async () => {
    const pending = deferred<ScanResult>();
    mocks.triggerEnrichmentScan.mockReturnValue(pending.promise);

    const controller = createEmptyLibraryController('overview');

    expect(controller.scanning).toBe(false);
    expect(controller.handlers.scanning).toBe(false);
    expect(controller.copy.action.label).toBe('Scan library');

    controller.handlers.onScan?.();

    expect(controller.scanning).toBe(true);
    expect(controller.handlers.scanning).toBe(true);
    expect(controller.copy.action.label).toBe('Scanning…');
    expect(controller.copy.action.disabled).toBe(true);
    expect(mocks.triggerEnrichmentScan).toHaveBeenCalledTimes(1);

    // Concurrent scan attempt while in flight must be ignored.
    controller.handlers.onScan?.();
    controller.copy.action.onclick?.();
    expect(mocks.triggerEnrichmentScan).toHaveBeenCalledTimes(1);

    pending.resolve({ ok: true });
    await pending.promise;
    await Promise.resolve();

    expect(controller.scanning).toBe(false);
    expect(controller.handlers.scanning).toBe(false);
    expect(controller.copy.action.label).toBe('Scan library');
    expect(controller.copy.action.disabled).toBe(false);
    expect(mocks.setPipelineOpen).toHaveBeenCalledTimes(1);
    expect(mocks.setPipelineOpen).toHaveBeenCalledWith(true, { opener: null });
    expect(mocks.toastError).not.toHaveBeenCalled();
  });

  it('surfaces API failure messages via toast.error without opening the pipeline overlay', async () => {
    mocks.triggerEnrichmentScan.mockResolvedValue({
      ok: false,
      message: 'Scan already running on server'
    });

    const controller = createEmptyLibraryController('overview');
    controller.handlers.onScan?.();
    await vi.waitFor(() => {
      expect(controller.scanning).toBe(false);
      expect(mocks.toastError).toHaveBeenCalledTimes(1);
    });

    expect(mocks.toastError).toHaveBeenCalledWith('Scan already running on server');
    expect(mocks.setPipelineOpen).not.toHaveBeenCalled();
  });

  it('surfaces thrown Error messages and fallback text via toast.error', async () => {
    mocks.triggerEnrichmentScan.mockRejectedValueOnce(new Error('Network offline'));

    const controller = createEmptyLibraryController('overview');
    controller.handlers.onScan?.();
    await vi.waitFor(() => {
      expect(controller.scanning).toBe(false);
      expect(mocks.toastError).toHaveBeenCalledTimes(1);
    });
    expect(mocks.toastError).toHaveBeenLastCalledWith('Network offline');

    mocks.triggerEnrichmentScan.mockRejectedValueOnce('unexpected failure');
    controller.handlers.onScan?.();
    await vi.waitFor(() => {
      expect(controller.scanning).toBe(false);
      expect(mocks.toastError).toHaveBeenCalledTimes(2);
    });
    expect(mocks.toastError).toHaveBeenLastCalledWith('Failed to start library scan');
    expect(mocks.setPipelineOpen).not.toHaveBeenCalled();
  });

  it('gates handlers.onAddFromLink reactively by canRequestMusic(page.data.user)', () => {
    currentUser = REQUESTER;
    const controller = createEmptyLibraryController('overview');

    expect(controller.handlers.onAddFromLink).toBeDefined();
    controller.handlers.onAddFromLink?.();
    expect(mocks.openAddLinkDialog).toHaveBeenCalledTimes(1);

    currentUser = MEMBER;
    expect(controller.handlers.onAddFromLink).toBeUndefined();

    currentUser = DEMO;
    expect(controller.handlers.onAddFromLink).toBeUndefined();
  });

  it('propagates reactive handlers when spread into overviewFilterEmptyState', async () => {
    const pending = deferred<ScanResult>();
    mocks.triggerEnrichmentScan.mockReturnValue(pending.promise);
    const onShowAll = vi.fn();

    const controller = createEmptyLibraryController('overview');
    function createFilterCopies() {
      const recents = $derived(
        overviewFilterEmptyState('recents', currentUser, {
          ...controller.handlers,
          onShowAll
        })
      );
      const discover = $derived(
        overviewFilterEmptyState('discover', currentUser, {
          ...controller.handlers,
          onShowAll
        })
      );
      return {
        get recents() {
          return recents;
        },
        get discover() {
          return discover;
        }
      };
    }
    const copies = createFilterCopies();

    expect(copies.recents.title).toBe('Nothing in Recents yet');
    expect(copies.recents.action.label).toBe('Scan library');
    expect(copies.recents.action.disabled).toBe(false);
    expect(copies.discover.title).toBe('Nothing to discover yet');
    expect(copies.discover.action.label).toBe('Scan library');
    expect(copies.discover.action.disabled).toBe(false);

    // Trigger scan from the recents empty state and confirm both filter copies update reactively.
    copies.recents.action.onclick?.();

    expect(copies.recents.action.label).toBe('Scanning…');
    expect(copies.recents.action.disabled).toBe(true);
    expect(copies.discover.action.label).toBe('Scanning…');
    expect(copies.discover.action.disabled).toBe(true);

    // Show all and Add from link secondary actions remain wired.
    copies.recents.secondaryActions.find((a) => a.label === 'Show all')?.onclick?.();
    expect(onShowAll).toHaveBeenCalledTimes(1);

    copies.recents.secondaryActions.find((a) => a.label === 'Add from link')?.onclick?.();
    expect(mocks.openAddLinkDialog).toHaveBeenCalledTimes(1);

    pending.resolve({ ok: true });
    await pending.promise;
    await Promise.resolve();

    expect(copies.recents.action.label).toBe('Scan library');
    expect(copies.recents.action.disabled).toBe(false);
    expect(copies.discover.action.label).toBe('Scan library');
    expect(copies.discover.action.disabled).toBe(false);
    expect(mocks.setPipelineOpen).toHaveBeenCalledWith(true, { opener: null });
  });

  it('captures the active opener element before scanning disables the trigger', async () => {
    class FakeElement {}
    const opener = new FakeElement() as unknown as HTMLElement;
    const body = new FakeElement() as unknown as HTMLElement;
    const documentElement = new FakeElement() as unknown as HTMLElement;
    const doc = { activeElement: opener, body, documentElement };
    vi.stubGlobal('HTMLElement', FakeElement);
    vi.stubGlobal('document', doc);

    try {
      const pending = deferred<ScanResult>();
      mocks.triggerEnrichmentScan.mockReturnValue(pending.promise);

      const controller = createEmptyLibraryController('overview');
      controller.handlers.onScan?.();
      expect(controller.scanning).toBe(true);

      // Simulate the browser blurring the disabled button to document.body while the scan triggers.
      doc.activeElement = body;

      pending.resolve({ ok: true });
      await pending.promise;
      await Promise.resolve();

      expect(mocks.setPipelineOpen).toHaveBeenCalledWith(true, { opener });
    } finally {
      vi.unstubAllGlobals();
    }
  });
});

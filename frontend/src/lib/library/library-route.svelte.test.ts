import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { EmptyLibraryAudience } from '#lib/library/empty-library-actions.ts';

type ScanResult = { ok: true } | { ok: false; message: string };

const mocks = vi.hoisted(() => ({
  getUser: (() => null) as () => EmptyLibraryAudience,
  getUrl: (() => new URL('http://localhost/library')) as () => URL,
  replaceUrl: vi.fn<(url: string | URL) => Promise<void>>(),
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
    },
    get url() {
      return mocks.getUrl();
    }
  }
}));

vi.mock('#lib/navigation/replace-url.ts', () => ({
  replaceUrl: mocks.replaceUrl
}));

vi.mock('svelte-sonner', () => ({
  toast: {
    error: mocks.toastError
  }
}));

vi.mock('#lib/api/enrichment.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api/enrichment.ts')>();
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

import {
  clearBrowseFilter,
  createEmptyLibraryController,
  createLibraryScanController,
  createLibrarySearchQuery,
  formatLibraryDesktopMeta
} from './library-route.svelte.ts';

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

  it('wires inline scan and manage secondary links for stats and directories surfaces', async () => {
    mocks.triggerEnrichmentScan.mockResolvedValue({ ok: true });

    for (const surface of ['stats', 'directories'] as const) {
      const controller = createEmptyLibraryController(surface);
      expect(controller.copy.action.label).toBe('Scan library');
      expect(controller.copy.secondaryActions.map((a) => a.label)).toEqual([
        'Check source folders',
        'Open Pipeline',
        'Connect Spotify'
      ]);

      controller.copy.action.onclick?.();
      await vi.waitFor(() => {
        expect(controller.scanning).toBe(false);
      });
    }

    expect(mocks.triggerEnrichmentScan).toHaveBeenCalledTimes(2);
    expect(mocks.setPipelineOpen).toHaveBeenCalledTimes(2);
  });
});

describe('createLibraryScanController', () => {
  beforeEach(() => {
    mocks.triggerEnrichmentScan.mockReset();
    mocks.setPipelineOpen.mockReset();
    mocks.toastError.mockReset();
  });

  it('triggers enrichment scan and opens pipelineOverlay on success', async () => {
    const pending = deferred<ScanResult>();
    mocks.triggerEnrichmentScan.mockReturnValue(pending.promise);

    const scanController = createLibraryScanController();
    expect(scanController.scanning).toBe(false);

    scanController.scan();
    expect(scanController.scanning).toBe(true);
    expect(mocks.triggerEnrichmentScan).toHaveBeenCalledTimes(1);

    pending.resolve({ ok: true });
    await pending.promise;
    await Promise.resolve();

    expect(scanController.scanning).toBe(false);
    expect(mocks.setPipelineOpen).toHaveBeenCalledWith(true, { opener: null });
  });
});

describe('clearBrowseFilter', () => {
  beforeEach(() => {
    mocks.replaceUrl.mockReset();
    mocks.getUrl = () => new URL('http://localhost/library');
  });

  it('removes the browse filter and the arrival search, and keeps other query parameters', () => {
    mocks.getUrl = () =>
      new URL('http://localhost/tracks?year=2024&artist=Radiohead&f=mh-liked&q=karma');

    clearBrowseFilter();

    expect(mocks.replaceUrl).toHaveBeenCalledTimes(1);
    expect(mocks.replaceUrl).toHaveBeenCalledWith('/tracks?f=mh-liked');
  });

  it('strips the query string completely when only year or artist were present', () => {
    mocks.getUrl = () => new URL('http://localhost/library?year=unknown');

    clearBrowseFilter();

    expect(mocks.replaceUrl).toHaveBeenCalledTimes(1);
    expect(mocks.replaceUrl).toHaveBeenCalledWith('/library');
  });
});

describe('createLibrarySearchQuery', () => {
  let storage: Map<string, string>;

  beforeEach(() => {
    storage = new Map<string, string>();
    vi.stubGlobal('window', {});
    vi.stubGlobal('sessionStorage', {
      getItem: (key: string) => storage.get(key) ?? null,
      setItem: (key: string, value: string) => {
        storage.set(key, value);
      }
    });
  });

  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('hydrates from and persists to sessionStorage under mh-lib-search:<view>', () => {
    storage.set('mh-lib-search:albums', 'OK Computer');

    const cleanup = $effect.root(() => {
      const search = createLibrarySearchQuery('albums');
      expect(search.value).toBe('OK Computer');

      search.value = 'Kid A';
      flushSync();
      expect(storage.get('mh-lib-search:albums')).toBe('Kid A');

      search.clear();
      flushSync();
      expect(search.value).toBe('');
      expect(storage.get('mh-lib-search:albums')).toBe('');
    });
    cleanup();
  });
});

describe('formatLibraryDesktopMeta', () => {
  it('formats track count, artist count, admin enrichment percentage, and sharedBySuffix', () => {
    expect(
      formatLibraryDesktopMeta({
        trackCount: 120,
        artistCount: 15,
        builtSongCount: 90,
        songCount: 120,
        isFriend: false,
        sharedBySuffix: ' · Shared by Alex'
      })
    ).toBe('120 tracks · 15 artists · 75.0% enriched · Shared by Alex');
  });

  it('omits enrichment percentage for friends', () => {
    expect(
      formatLibraryDesktopMeta({
        trackCount: 1,
        artistCount: 1,
        builtSongCount: 1,
        songCount: 1,
        isFriend: true,
        sharedBySuffix: ''
      })
    ).toBe('1 track · 1 artist');
  });
});

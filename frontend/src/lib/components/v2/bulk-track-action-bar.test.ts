import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  BULK_BAR_CONTENT_ROOT_SELECTOR,
  BULK_BAR_STICKY_PAD_PROPERTY,
  formatStickyBarPad,
  observeBulkBarStickyPad,
  selectAllWithFocusHandoff
} from '#lib/components/v2/bulk-track-action-bar.ts';
import type { TrackSelection } from '#lib/track-selection.svelte.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/state', () => ({ updated: { current: false } }));

const { default: BulkTrackActionBar } = await import('./BulkTrackActionBar.svelte');

function createSelectionStub(overrides: Partial<TrackSelection> = {}): TrackSelection {
  return {
    count: 2,
    active: true,
    allSelected: false,
    selectedSongs: [],
    selectedSongIds: [1, 2],
    maxSelection: 1000,
    isSelected: () => false,
    enterMode: vi.fn(),
    toggleMode: vi.fn(),
    toggle: vi.fn(),
    selectRange: vi.fn(),
    selectAll: vi.fn(),
    selectNone: vi.fn(),
    clear: vi.fn(),
    handleRowClick: vi.fn(() => false),
    handleCheckboxClick: vi.fn(),
    handleKeydown: vi.fn(() => false),
    ...overrides
  };
}

type FakeElementOptions = {
  isConnected?: boolean;
  disabled?: boolean;
};

function fakeButton(options: FakeElementOptions = {}) {
  const el = {
    isConnected: options.isConnected ?? true,
    hidden: false,
    disabled: options.disabled ?? false,
    inert: false,
    focus: vi.fn(),
    contains: (node: Node | null) => node === (el as unknown as Node),
    getAttribute: () => null,
    hasAttribute: (name: string) => name === 'disabled' && Boolean(options.disabled),
    closest: () => null
  };
  return el as unknown as HTMLElement & {
    focus: ReturnType<typeof vi.fn>;
    isConnected: boolean;
  };
}

function installFakeDocument(activeElement: unknown) {
  const body = fakeButton();
  const doc = {
    activeElement,
    body,
    documentElement: fakeButton()
  };
  vi.stubGlobal('document', doc);
  return doc;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('BulkTrackActionBar surface markup', () => {
  it('renders mh-glass, mh-chrome, and border-control-border without border-border/80', () => {
    const html = render(BulkTrackActionBar, {
      props: {
        selection: createSelectionStub({ active: true, count: 2, allSelected: false }),
        totalCount: 10
      }
    }).body;

    const toolbarMatch = html.match(/<div\b[^>]*data-mh-bulk-action-bar=""[^>]*>/);
    expect(toolbarMatch).not.toBeNull();
    const toolbarTag = toolbarMatch?.[0] ?? '';
    expect(toolbarTag).toContain('mh-glass');
    expect(toolbarTag).toContain('mh-chrome');
    expect(toolbarTag).toContain('border-control-border');
    expect(toolbarTag).not.toContain('border-border/80');
    expect(html).toContain('Select all');
  });

  it('renders Clear button when all tracks are selected and hides toolbar when inactive', () => {
    const allSelectedHtml = render(BulkTrackActionBar, {
      props: {
        selection: createSelectionStub({ active: true, count: 10, allSelected: true }),
        totalCount: 10
      }
    }).body;
    expect(allSelectedHtml).toContain('Clear');
    expect(allSelectedHtml).not.toContain('Select all');

    const inactiveHtml = render(BulkTrackActionBar, {
      props: {
        selection: createSelectionStub({ active: false, count: 0, allSelected: false }),
        totalCount: 10
      }
    }).body;
    expect(inactiveHtml).not.toContain('data-mh-bulk-action-bar');
  });
});

describe('observeBulkBarStickyPad', () => {
  it('measures toolbar height into --mh-sticky-bar-pad on [data-mh-content] and clears on cleanup', () => {
    const callbacks: ResizeObserverCallback[] = [];
    const observe = vi.fn();
    const disconnect = vi.fn();

    class FakeResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        callbacks.push(cb);
      }
      observe = observe;
      disconnect = disconnect;
      unobserve = vi.fn();
    }
    vi.stubGlobal('ResizeObserver', FakeResizeObserver);

    const setProperty = vi.fn();
    const removeProperty = vi.fn();
    const contentRoot = {
      style: { setProperty, removeProperty }
    } as unknown as HTMLElement;

    const barEl = {
      closest: vi.fn((selector: string) =>
        selector === BULK_BAR_CONTENT_ROOT_SELECTOR ? contentRoot : null
      )
    } as unknown as HTMLElement;

    const cleanup = observeBulkBarStickyPad(barEl);
    expect(barEl.closest).toHaveBeenCalledWith(BULK_BAR_CONTENT_ROOT_SELECTOR);
    expect(observe).toHaveBeenCalledExactlyOnceWith(barEl);
    expect(callbacks).toHaveLength(1);
    const emitResize = (entry: Partial<ResizeObserverEntry>) => {
      callbacks[0]?.([entry as ResizeObserverEntry], {} as ResizeObserver);
    };

    // Initial layout measurement via borderBoxSize.
    emitResize({
      borderBoxSize: [{ blockSize: 52.4, inlineSize: 600 }],
      contentRect: { height: 50 } as DOMRectReadOnly
    });
    expect(setProperty).toHaveBeenCalledWith(BULK_BAR_STICKY_PAD_PROPERTY, formatStickyBarPad(52));

    // Redundant resize with same rounded height should not rewrite style.
    emitResize({
      borderBoxSize: [{ blockSize: 52.1, inlineSize: 580 }],
      contentRect: { height: 50 } as DOMRectReadOnly
    });
    expect(setProperty).toHaveBeenCalledTimes(1);

    // Toolbar wraps to two lines -> updates --mh-sticky-bar-pad via contentRect fallback.
    emitResize({
      borderBoxSize: [],
      contentRect: { height: 96.6 } as DOMRectReadOnly
    });
    expect(setProperty).toHaveBeenLastCalledWith(
      BULK_BAR_STICKY_PAD_PROPERTY,
      formatStickyBarPad(97)
    );

    // Zero height removes the property.
    emitResize({
      borderBoxSize: [{ blockSize: 0, inlineSize: 0 }],
      contentRect: { height: 0 } as DOMRectReadOnly
    });
    expect(removeProperty).toHaveBeenCalledWith(BULK_BAR_STICKY_PAD_PROPERTY);

    // Deactivation or unmount disconnects observer and clears property.
    cleanup();
    expect(disconnect).toHaveBeenCalledOnce();
    expect(removeProperty).toHaveBeenLastCalledWith(BULK_BAR_STICKY_PAD_PROPERTY);
  });

  it('no-ops cleanly when [data-mh-content] ancestor or ResizeObserver is missing', () => {
    vi.stubGlobal('ResizeObserver', undefined);
    const barEl = { closest: vi.fn(() => null) } as unknown as HTMLElement;
    expect(() => observeBulkBarStickyPad(barEl)()).not.toThrow();

    class FakeResizeObserver {
      observe = vi.fn();
      disconnect = vi.fn();
      unobserve = vi.fn();
    }
    vi.stubGlobal('ResizeObserver', FakeResizeObserver);
    expect(() => observeBulkBarStickyPad(barEl)()).not.toThrow();
  });
});

describe('selectAllWithFocusHandoff', () => {
  it('moves focus to the replacement Clear button after tick() when Select all unmounts', async () => {
    const selectAllBtn = fakeButton();
    const clearBtn = fakeButton();
    const dismissBtn = fakeButton();
    const doc = installFakeDocument(selectAllBtn);

    let clearMounted = false;
    let selectAllMounted = true;
    const selectAll = vi.fn(() => {
      // Simulates Svelte unmounting Select all (dropping focus to document.body)
      // and mounting Clear on the next tick.
      selectAllMounted = false;
      selectAllBtn.isConnected = false;
      doc.activeElement = doc.body;
    });

    const pending = selectAllWithFocusHandoff({
      container: selectAllBtn,
      selectAll,
      getClearButton: () => (clearMounted ? clearBtn : null),
      getSelectAllButton: () => (selectAllMounted ? selectAllBtn : null),
      getDismissButton: () => dismissBtn
    });

    expect(selectAll).toHaveBeenCalledOnce();
    expect(clearBtn.focus).not.toHaveBeenCalled();

    clearMounted = true;
    const focused = await pending;
    expect(focused).toBe(clearBtn);
    expect(clearBtn.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(dismissBtn.focus).not.toHaveBeenCalled();
  });

  it('falls back to the dismiss button when Clear is unavailable after Select all unmounts', async () => {
    const selectAllBtn = fakeButton();
    const dismissBtn = fakeButton();
    const doc = installFakeDocument(selectAllBtn);

    const focused = await selectAllWithFocusHandoff({
      container: selectAllBtn,
      selectAll: () => {
        selectAllBtn.isConnected = false;
        doc.activeElement = doc.body;
      },
      getClearButton: () => null,
      getSelectAllButton: () => null,
      getDismissButton: () => dismissBtn
    });

    expect(focused).toBe(dismissBtn);
    expect(dismissBtn.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
  });

  it('does not steal focus when focus was outside the Select all button', async () => {
    const outside = fakeButton();
    const selectAllBtn = fakeButton();
    const clearBtn = fakeButton();
    const dismissBtn = fakeButton();
    installFakeDocument(outside);

    const focused = await selectAllWithFocusHandoff({
      container: selectAllBtn,
      selectAll: vi.fn(),
      getClearButton: () => clearBtn,
      getDismissButton: () => dismissBtn
    });

    expect(focused).toBeNull();
    expect(clearBtn.focus).not.toHaveBeenCalled();
    expect(dismissBtn.focus).not.toHaveBeenCalled();
  });
});

describe('app.css scrollport sticky bar clearance', () => {
  it('includes --mh-sticky-bar-pad in vertical scrollport padding-bottom and scroll-padding-bottom', () => {
    const appCss = readFileSync(resolve(import.meta.dirname, '../../../app.css'), 'utf8');
    expect(appCss).toContain(
      'padding-bottom: calc(var(--mh-content-pad, 0px) + var(--mh-sticky-bar-pad, 0px));'
    );
    expect(appCss).toContain(
      'scroll-padding-bottom: calc(var(--mh-content-pad, 0px) + var(--mh-sticky-bar-pad, 0px));'
    );
  });
});

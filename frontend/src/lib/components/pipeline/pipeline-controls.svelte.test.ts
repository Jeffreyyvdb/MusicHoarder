import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { flushSync, tick } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  JOB_CONFIRM_COPY,
  pipelineOverlay,
  type StageKey
} from '#lib/stores/pipeline-overlay.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import {
  createPipelineConfirm,
  createPipelineDrawerFocus,
  hasOpenModalDialog,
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

type FakeElementOptions = {
  isConnected?: boolean;
  hidden?: boolean;
  disabled?: boolean;
  display?: string;
  attrs?: Record<string, string>;
  children?: unknown[];
};

function fakeElement(options: FakeElementOptions = {}) {
  const attrs = new Map<string, string>(Object.entries(options.attrs ?? {}));
  if (options.hidden) attrs.set('hidden', '');
  if (options.disabled) attrs.set('disabled', '');
  const children = new Set<unknown>(options.children);

  const el: Record<string, unknown> = {
    isConnected: options.isConnected ?? true,
    hidden: options.hidden ?? false,
    disabled: options.disabled ?? false,
    inert: false,
    computedDisplay: options.display ?? 'flex',
    focus: vi.fn(),
    getAttribute: (name: string) => attrs.get(name) ?? null,
    hasAttribute: (name: string) => attrs.has(name),
    closest: () => null,
    contains: (node: Node | null) => node === (el as unknown as Node) || children.has(node)
  };
  return el as unknown as HTMLElement & {
    focus: ReturnType<typeof vi.fn>;
    disabled: boolean;
    isConnected: boolean;
    computedDisplay: string;
  };
}

function fakeEscapeEvent(
  overrides: Partial<{
    key: string;
    defaultPrevented: boolean;
    altKey: boolean;
    ctrlKey: boolean;
    metaKey: boolean;
  }> = {}
) {
  return {
    key: overrides.key ?? 'Escape',
    defaultPrevented: overrides.defaultPrevented ?? false,
    altKey: overrides.altKey ?? false,
    ctrlKey: overrides.ctrlKey ?? false,
    metaKey: overrides.metaKey ?? false,
    preventDefault: vi.fn()
  };
}

function installFakeDom(options: {
  activeElement?: unknown;
  mainContent?: HTMLElement | null;
  modals?: HTMLElement[];
  storage?: Record<string, string>;
}) {
  const body = fakeElement();
  const documentElement = fakeElement();
  const store = new Map<string, string>(Object.entries(options.storage ?? {}));
  const modals = options.modals ?? [];

  class FakeElement {}
  vi.stubGlobal('Element', FakeElement);
  vi.stubGlobal('HTMLElement', FakeElement);

  const attachProto = (el: unknown) => {
    if (el && typeof el === 'object') Object.setPrototypeOf(el, FakeElement.prototype);
  };
  attachProto(body);
  attachProto(documentElement);
  if (options.activeElement) attachProto(options.activeElement);
  if (options.mainContent) attachProto(options.mainContent);
  for (const modal of modals) attachProto(modal);

  const doc = {
    activeElement: options.activeElement ?? body,
    body,
    documentElement,
    visibilityState: 'hidden',
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    querySelector: (selector: string) =>
      selector === '#mh-content' ? (options.mainContent ?? null) : null,
    querySelectorAll: () => modals
  };

  vi.stubGlobal('document', doc);
  vi.stubGlobal('window', {
    localStorage: {
      getItem: (key: string) => store.get(key) ?? null,
      setItem: (key: string, value: string) => {
        store.set(key, value);
      }
    }
  });
  vi.stubGlobal('getComputedStyle', (el: { computedDisplay?: string }) => ({
    display: el?.computedDisplay ?? 'flex',
    visibility: 'visible'
  }));
  class FakeEventSource {
    addEventListener = vi.fn();
    removeEventListener = vi.fn();
    close = vi.fn();
    onerror: (() => void) | null = null;
  }
  vi.stubGlobal('EventSource', FakeEventSource);
  vi.stubGlobal('fetch', vi.fn().mockRejectedValue(new Error('network disabled in unit test')));

  return { doc, attachProto, modals };
}

describe('createPipelineDrawerFocus and pipelineOverlay opener tracking', () => {
  afterEach(() => {
    pipelineOverlay.setOpen(false);
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it('moves focus into the drawer after tick() on user-driven open', async () => {
    const opener = fakeElement();
    const drawer = fakeElement({ attrs: { tabindex: '-1' } });
    const main = fakeElement({ attrs: { id: 'mh-content', tabindex: '-1' } });
    const { doc, attachProto } = installFakeDom({ activeElement: opener, mainContent: main });
    attachProto(drawer);

    drawer.focus.mockImplementation(() => {
      doc.activeElement = drawer;
    });

    pipelineOverlay.setOpen(true, { opener });
    expect(pipelineOverlay.isOpen).toBe(true);

    const cleanup = $effect.root(() => {
      createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => false
      });
    });

    flushSync();
    // Focus happens after tick(), not synchronously during effect execution.
    expect(drawer.focus).not.toHaveBeenCalled();

    await tick();
    expect(drawer.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(doc.activeElement).toBe(drawer);

    cleanup();
  });

  it('does not hijack focus when mount() restores persisted localStorage state on page load', async () => {
    const pageControl = fakeElement();
    const drawer = fakeElement({ attrs: { tabindex: '-1' } });
    const { doc, attachProto } = installFakeDom({
      activeElement: pageControl,
      storage: { 'mh:pipeline-open': '1' }
    });
    attachProto(drawer);

    const unmountStore = pipelineOverlay.mount();
    expect(pipelineOverlay.isOpen).toBe(true);

    const cleanup = $effect.root(() => {
      createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => false
      });
    });

    flushSync();
    await tick();

    expect(drawer.focus).not.toHaveBeenCalled();
    expect(doc.activeElement).toBe(pageControl);

    cleanup();
    unmountStore();
  });

  it('skips focus entry and Escape handling when the drawer is hidden on mobile viewports', async () => {
    const opener = fakeElement();
    const hiddenDrawer = fakeElement({ display: 'none', attrs: { tabindex: '-1' } });
    const { attachProto } = installFakeDom({ activeElement: opener });
    attachProto(hiddenDrawer);

    pipelineOverlay.setOpen(true, { opener });

    let controller!: ReturnType<typeof createPipelineDrawerFocus>;
    const cleanup = $effect.root(() => {
      controller = createPipelineDrawerFocus({
        getDrawerEl: () => hiddenDrawer,
        isConfirmOpen: () => false
      });
    });

    flushSync();
    await tick();
    expect(hiddenDrawer.focus).not.toHaveBeenCalled();

    const esc = fakeEscapeEvent();
    controller.handleKeydown(esc);
    expect(esc.preventDefault).not.toHaveBeenCalled();
    expect(pipelineOverlay.isOpen).toBe(true);

    cleanup();
  });

  it('dismisses on Escape and returns focus to an enabled opener', async () => {
    const opener = fakeElement();
    const closeBtn = fakeElement();
    const drawer = fakeElement({ attrs: { tabindex: '-1' }, children: [closeBtn] });
    const main = fakeElement({ attrs: { id: 'mh-content', tabindex: '-1' } });
    const { doc, attachProto } = installFakeDom({ activeElement: opener, mainContent: main });
    attachProto(drawer);
    attachProto(closeBtn);

    pipelineOverlay.setOpen(true, { opener });

    let controller!: ReturnType<typeof createPipelineDrawerFocus>;
    const cleanup = $effect.root(() => {
      controller = createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => false
      });
    });
    flushSync();
    await tick();

    // User tabs to a control inside the drawer and presses Escape.
    doc.activeElement = closeBtn;
    const esc = fakeEscapeEvent();
    controller.handleKeydown(esc);

    expect(esc.preventDefault).toHaveBeenCalledOnce();
    expect(pipelineOverlay.isOpen).toBe(false);

    // Simulate unmount dropping focus to document.body before tick resolves.
    doc.activeElement = doc.body;
    await tick();

    expect(opener.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
    expect(main.focus).not.toHaveBeenCalled();

    cleanup();
  });

  it('ignores Escape while PipelineConfirmDialog, another modal dialog, or defaultPrevented is active', async () => {
    const drawer = fakeElement({ attrs: { tabindex: '-1' } });
    const openModal = fakeElement({ attrs: { role: 'dialog', 'aria-modal': 'true' } });
    const { attachProto, modals } = installFakeDom({ activeElement: drawer });
    attachProto(drawer);
    attachProto(openModal);

    let confirmOpen = true;
    pipelineOverlay.setOpen(true, { focusOnOpen: false });

    let controller!: ReturnType<typeof createPipelineDrawerFocus>;
    const cleanup = $effect.root(() => {
      controller = createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => confirmOpen
      });
    });

    // Nested PipelineConfirmDialog takes Escape precedence.
    const escWithConfirm = fakeEscapeEvent();
    controller.handleKeydown(escWithConfirm);
    expect(escWithConfirm.preventDefault).not.toHaveBeenCalled();
    expect(pipelineOverlay.isOpen).toBe(true);

    // Another open modal dialog takes Escape precedence.
    confirmOpen = false;
    modals.push(openModal);
    expect(hasOpenModalDialog()).toBe(true);
    const escWithModal = fakeEscapeEvent();
    controller.handleKeydown(escWithModal);
    expect(escWithModal.preventDefault).not.toHaveBeenCalled();
    expect(pipelineOverlay.isOpen).toBe(true);

    // Already-prevented Escape event is ignored.
    modals.length = 0;
    const preventedEsc = fakeEscapeEvent({ defaultPrevented: true });
    controller.handleKeydown(preventedEsc);
    expect(preventedEsc.preventDefault).not.toHaveBeenCalled();
    expect(pipelineOverlay.isOpen).toBe(true);

    // Once no modal or confirm dialog is active, Escape closes the drawer.
    const finalEsc = fakeEscapeEvent();
    controller.handleKeydown(finalEsc);
    expect(finalEsc.preventDefault).toHaveBeenCalledOnce();
    expect(pipelineOverlay.isOpen).toBe(false);

    cleanup();
  });

  it('falls back to #mh-content when the opener (e.g. Rescan) is disabled or disconnected', async () => {
    const rescanBtn = fakeElement({ disabled: false });
    const drawer = fakeElement({ attrs: { tabindex: '-1' } });
    const main = fakeElement({ attrs: { id: 'mh-content', tabindex: '-1' } });
    const { doc, attachProto } = installFakeDom({ activeElement: rescanBtn, mainContent: main });
    attachProto(drawer);

    pipelineOverlay.setOpen(true, { opener: rescanBtn });

    let controller!: ReturnType<typeof createPipelineDrawerFocus>;
    const cleanup = $effect.root(() => {
      controller = createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => false
      });
    });
    flushSync();
    await tick();

    // Rescan becomes disabled while the scan is running.
    rescanBtn.disabled = true;
    doc.activeElement = drawer;
    controller.closeDrawer();
    doc.activeElement = doc.body;
    await tick();

    expect(rescanBtn.focus).not.toHaveBeenCalled();
    expect(main.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    // Reopen and simulate navigating away so the opener is disconnected.
    main.focus.mockClear();
    const detachedOpener = fakeElement({ isConnected: false });
    attachProto(detachedOpener);
    pipelineOverlay.setOpen(true, { opener: detachedOpener, focusOnOpen: false });
    doc.activeElement = drawer;
    controller.closeDrawer();
    doc.activeElement = doc.body;
    await tick();

    expect(detachedOpener.focus).not.toHaveBeenCalled();
    expect(main.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });

    cleanup();
  });

  it('does not hijack focus on close when focus has already moved outside the drawer', async () => {
    const opener = fakeElement();
    const sidebarLink = fakeElement();
    const drawer = fakeElement({ attrs: { tabindex: '-1' } });
    const main = fakeElement({ attrs: { id: 'mh-content', tabindex: '-1' } });
    const { doc, attachProto } = installFakeDom({ activeElement: opener, mainContent: main });
    attachProto(drawer);
    attachProto(sidebarLink);

    pipelineOverlay.setOpen(true, { opener, focusOnOpen: false });

    let controller!: ReturnType<typeof createPipelineDrawerFocus>;
    const cleanup = $effect.root(() => {
      controller = createPipelineDrawerFocus({
        getDrawerEl: () => drawer,
        isConfirmOpen: () => false
      });
    });

    doc.activeElement = sidebarLink;
    controller.closeDrawer();
    await tick();

    expect(pipelineOverlay.isOpen).toBe(false);
    expect(opener.focus).not.toHaveBeenCalled();
    expect(main.focus).not.toHaveBeenCalled();

    cleanup();
  });

  it('wires ImportPipelineDrawer, PipelineHomeV2, and library-route opener capture contracts', () => {
    const srcRoot = join(import.meta.dirname, '..', '..', '..');
    const drawerSrc = readFileSync(
      join(srcRoot, 'lib/components/pipeline/ImportPipelineDrawer.svelte'),
      'utf8'
    );
    expect(drawerSrc).toContain('bind:this={drawerEl}');
    expect(drawerSrc).toContain('tabindex="-1"');
    expect(drawerSrc).toContain('<svelte:window onkeydown={drawerFocus.handleKeydown} />');
    expect(drawerSrc).toContain('aria-label="Close import pipeline"');
    expect(drawerSrc).toContain('onclick={drawerFocus.closeDrawer}');

    const homeSrc = readFileSync(join(srcRoot, 'lib/components/v2/PipelineHomeV2.svelte'), 'utf8');
    expect(homeSrc).toContain('pipelineOverlay.setOpen(true, { opener })');

    const libRouteSrc = readFileSync(join(srcRoot, 'lib/library/library-route.svelte.ts'), 'utf8');
    expect(libRouteSrc).toContain('pipelineOverlay.setOpen(true, { opener })');
  });
});

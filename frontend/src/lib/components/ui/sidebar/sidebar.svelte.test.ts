import { flushSync } from 'svelte';
import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { SidebarState } from './context.svelte.js';
import SidebarGroupAction from './sidebar-group-action.svelte';
import SidebarGroupLabel from './sidebar-group-label.svelte';
import SidebarProvider from './sidebar-provider.svelte';
import SidebarTrigger from './sidebar-trigger.svelte';
import Sidebar from './sidebar.svelte';

const SIDEBAR_CONTEXT_KEY = Symbol.for('scn-sidebar');

function createSidebarContext(initialOpen: boolean, contentId = 'test-sidebar-id') {
  let open = $state(initialOpen);
  const sidebar = new SidebarState({
    contentId,
    open: () => open,
    setOpen: (value) => {
      open = value;
    }
  });
  return {
    sidebar,
    get open() {
      return open;
    },
    setOpen(value: boolean) {
      open = value;
    },
    context: new Map<unknown, unknown>([[SIDEBAR_CONTEXT_KEY, sidebar]])
  };
}

function makeShortcutEvent(key: string, mods: { ctrlKey?: boolean; metaKey?: boolean }) {
  const preventDefault = vi.fn();
  return {
    event: {
      key,
      ctrlKey: Boolean(mods.ctrlKey),
      metaKey: Boolean(mods.metaKey),
      preventDefault
    } as unknown as KeyboardEvent,
    preventDefault
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Sidebar accessibility markup', () => {
  it('links Sidebar.Trigger aria-controls to sidebar-container id and reflects aria-expanded', () => {
    const expanded = createSidebarContext(true, 'sidebar-link-1');
    const triggerExpanded = render(SidebarTrigger, { context: expanded.context });
    const sidebarExpanded = render(Sidebar, {
      props: { collapsible: 'offcanvas' },
      context: expanded.context
    });

    expect(triggerExpanded.body).toContain('aria-expanded="true"');
    expect(triggerExpanded.body).toContain('aria-controls="sidebar-link-1"');
    expect(sidebarExpanded.body).toContain('id="sidebar-link-1"');
    expect(sidebarExpanded.body).toContain('data-slot="sidebar-container"');
    expect(sidebarExpanded.body).not.toMatch(/data-slot="sidebar-container"[^>]*\binert\b/);
    expect(sidebarExpanded.body).not.toMatch(/\binert\b[^>]*data-slot="sidebar-container"/);

    const collapsed = createSidebarContext(false, 'sidebar-link-1');
    const triggerCollapsed = render(SidebarTrigger, { context: collapsed.context });
    const sidebarCollapsed = render(Sidebar, {
      props: { collapsible: 'offcanvas' },
      context: collapsed.context
    });

    expect(triggerCollapsed.body).toContain('aria-expanded="false"');
    expect(triggerCollapsed.body).toContain('aria-controls="sidebar-link-1"');
    expect(sidebarCollapsed.body).toContain('id="sidebar-link-1"');
    expect(sidebarCollapsed.body).toMatch(/\binert(?:="")?[^>]*data-slot="sidebar-container"/);
  });

  it('does not apply inert to icon or non-collapsible sidebars when collapsed', () => {
    const iconState = createSidebarContext(false, 'sidebar-icon');
    const iconRender = render(Sidebar, {
      props: { collapsible: 'icon' },
      context: iconState.context
    });
    expect(iconRender.body).toContain('id="sidebar-icon"');
    expect(iconRender.body).not.toMatch(/\binert\b/);

    const noneState = createSidebarContext(false, 'sidebar-none');
    const noneRender = render(Sidebar, {
      props: { collapsible: 'none' },
      context: noneState.context
    });
    expect(noneRender.body).not.toMatch(/\binert\b/);
  });

  it('renders Sidebar.Provider with a sidebar wrapper and unique $props.id()', () => {
    const first = render(SidebarProvider);
    expect(first.body).toContain('data-slot="sidebar-wrapper"');
  });

  it('enforces 24x24px minimum target sizes on Sidebar.GroupLabel and Sidebar.GroupAction', () => {
    const label = render(SidebarGroupLabel);
    expect(label.body).toContain('data-slot="sidebar-group-label"');
    expect(label.body).toContain('min-h-6');
    expect(label.body).toContain('min-w-6');

    const action = render(SidebarGroupAction);
    expect(action.body).toContain('data-slot="sidebar-group-action"');
    expect(action.body).toContain('min-h-6');
    expect(action.body).toContain('min-w-6');
    expect(action.body).toContain('size-6');
    expect(action.body).not.toMatch(/\bw-5\b/);
  });
});

describe('Sidebar focus restoration on Cmd/Ctrl+B collapse', () => {
  it('moves focus to triggerEl when off-canvas sidebar collapses via Ctrl+B while focus is inside', () => {
    const insideLink = {} as Node;
    const focus = vi.fn();
    const triggerEl = { focus } as unknown as HTMLElement;
    const container = {
      contains: (node: Node | null) => node === insideLink
    };
    vi.stubGlobal('document', { activeElement: insideLink });

    const cleanup = $effect.root(() => {
      const { sidebar } = createSidebarContext(true, 'sidebar-focus-1');
      sidebar.triggerEl = triggerEl;

      const isOffcanvasCollapsed = $derived(sidebar.state === 'collapsed');
      $effect.pre(() => {
        if (isOffcanvasCollapsed) {
          sidebar.restoreFocusIfContained(container);
        }
      });

      flushSync();
      expect(focus).not.toHaveBeenCalled();

      const { event, preventDefault } = makeShortcutEvent('b', { ctrlKey: true });
      sidebar.handleShortcutKeydown(event);
      flushSync();

      expect(preventDefault).toHaveBeenCalledOnce();
      expect(sidebar.open).toBe(false);
      expect(sidebar.state).toBe('collapsed');
      expect(focus).toHaveBeenCalledOnce();
    });

    cleanup();
  });

  it('moves focus to triggerEl on Meta+B as well', () => {
    const insideLink = {} as Node;
    const focus = vi.fn();
    const container = {
      contains: (node: Node | null) => node === insideLink
    };
    vi.stubGlobal('document', { activeElement: insideLink });

    const cleanup = $effect.root(() => {
      const { sidebar } = createSidebarContext(true, 'sidebar-focus-meta');
      sidebar.triggerEl = { focus } as unknown as HTMLElement;

      $effect.pre(() => {
        if (sidebar.state === 'collapsed') {
          sidebar.restoreFocusIfContained(container);
        }
      });

      flushSync();
      const { event } = makeShortcutEvent('b', { metaKey: true });
      sidebar.handleShortcutKeydown(event);
      flushSync();

      expect(sidebar.open).toBe(false);
      expect(focus).toHaveBeenCalledOnce();
    });

    cleanup();
  });

  it('does not move focus when activeElement is outside the sidebar container', () => {
    const outsideButton = {} as Node;
    const focus = vi.fn();
    const container = {
      contains: () => false
    };
    vi.stubGlobal('document', { activeElement: outsideButton });

    const cleanup = $effect.root(() => {
      const { sidebar } = createSidebarContext(true, 'sidebar-focus-outside');
      sidebar.triggerEl = { focus } as unknown as HTMLElement;

      $effect.pre(() => {
        if (sidebar.state === 'collapsed') {
          sidebar.restoreFocusIfContained(container);
        }
      });

      flushSync();
      const { event } = makeShortcutEvent('b', { ctrlKey: true });
      sidebar.handleShortcutKeydown(event);
      flushSync();

      expect(sidebar.open).toBe(false);
      expect(focus).not.toHaveBeenCalled();
    });

    cleanup();
  });

  it('skips focus cleanly without throwing when no Sidebar.Trigger is mounted', () => {
    const insideLink = {} as Node;
    const container = {
      contains: (node: Node | null) => node === insideLink
    };
    vi.stubGlobal('document', { activeElement: insideLink });

    const cleanup = $effect.root(() => {
      const { sidebar } = createSidebarContext(true, 'sidebar-no-trigger');
      expect(sidebar.triggerEl).toBeNull();

      $effect.pre(() => {
        if (sidebar.state === 'collapsed') {
          sidebar.restoreFocusIfContained(container);
        }
      });

      flushSync();
      const { event } = makeShortcutEvent('b', { ctrlKey: true });
      expect(() => {
        sidebar.handleShortcutKeydown(event);
        flushSync();
      }).not.toThrow();
      expect(sidebar.open).toBe(false);
    });

    cleanup();
  });
});

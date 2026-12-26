import { render } from 'svelte/server';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { SidebarState } from './context.svelte.js';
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
});

describe('Sidebar focus restoration on Cmd/Ctrl+B collapse', () => {
  it.each([
    ['Ctrl inside', { ctrlKey: true }, true, 1],
    ['Meta inside', { metaKey: true }, true, 1],
    ['Ctrl outside', { ctrlKey: true }, false, 0]
  ] as const)('%s', (_label, mods, inside, focusCount) => {
    const node = {} as Node;
    const focus = vi.fn();
    const container = {
      contains: (active: Node | null) => inside && active === node
    };
    vi.stubGlobal('document', { activeElement: node });

    const { sidebar } = createSidebarContext(true, 'sidebar-focus');
    sidebar.triggerEl = { focus } as unknown as HTMLElement;

    const { event, preventDefault } = makeShortcutEvent('b', mods);
    sidebar.handleShortcutKeydown(event);

    expect(preventDefault).toHaveBeenCalledOnce();
    expect(sidebar.state).toBe('collapsed');
    sidebar.restoreFocusIfContained(container);
    expect(focus).toHaveBeenCalledTimes(focusCount);
  });
});

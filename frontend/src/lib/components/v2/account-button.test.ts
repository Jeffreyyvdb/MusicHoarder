import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';

let mobileFlag = false;
let canSetServerFlag = true;
let pipelineRunningFlag = false;
let inboxCountFlag = 0;

type CapturedOverlay = {
  active: boolean;
  keepMounted?: boolean;
  load: () => Promise<unknown>;
  onError?: (err: unknown) => void;
  children?: (renderer: unknown, component: unknown) => void;
  fallback?: (renderer: unknown) => void;
  error?: (
    renderer: unknown,
    retry: () => void,
    info: { error: unknown; isChunkError: boolean; reload: () => void }
  ) => void;
};

type CapturedPanelProps = {
  presentation: 'sheet' | 'menu';
  close: () => void;
  onstorage: () => void;
  onchangeserver: () => void;
};

let capturedOverlays: CapturedOverlay[] = [];
let capturedOnCloseAutoFocus: ((event: Event) => void) | undefined;
let capturedPanelProps: CapturedPanelProps | undefined;
let renderPanelInOverlay = false;
let renderFallbackInOverlay = false;
let renderDesktopMenuFallback = false;
let renderDesktopMenuError = false;
let desktopMenuIsChunkError = false;
let storageDialogOpen = false;
const desktopMenuHolder: { component?: unknown } = {};

vi.mock('$app/state', () => ({
  page: {
    data: {
      user: {
        id: 'u1',
        displayName: 'Alice Example',
        email: 'alice@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: []
      }
    }
  }
}));

vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mobileFlag;
    }
  }
}));

vi.mock('#lib/native/shell.ts', () => ({
  canSetServer: () => canSetServerFlag
}));

vi.mock('#lib/stores/nav-badges.svelte.ts', () => ({
  inboxBadgeCount: () => inboxCountFlag
}));

vi.mock('#lib/stores/pipeline-overlay.svelte.ts', () => ({
  pipelineOverlay: {
    get isAnyRunning() {
      return pipelineRunningFlag;
    }
  }
}));

vi.mock('#lib/stores/storage-usage.svelte.ts', () => ({
  storageUsage: {
    get dialogOpen() {
      return storageDialogOpen;
    },
    set dialogOpen(next: boolean) {
      storageDialogOpen = next;
    }
  }
}));

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => ({
  Root: (
    renderer: unknown,
    props?: {
      onCloseAutoFocus?: (event: Event) => void;
      children?: (r: unknown) => void;
    }
  ) => {
    capturedOnCloseAutoFocus = props?.onCloseAutoFocus;
    props?.children?.(renderer);
  },
  Action: () => {}
}));

vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => ({
  Root: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  },
  Trigger: (
    renderer: unknown,
    props?: { 'aria-label'?: string; children?: (r: unknown) => void }
  ) => {
    const out = renderer as { push: (s: string) => void };
    out.push(`<button type="button" aria-label="${props?.['aria-label'] ?? ''}">`);
    props?.children?.(renderer);
    out.push('</button>');
  },
  Content: (
    renderer: unknown,
    props?: {
      onCloseAutoFocus?: (event: Event) => void;
      children?: (r: unknown) => void;
    }
  ) => {
    capturedOnCloseAutoFocus = props?.onCloseAutoFocus;
    props?.children?.(renderer);
  }
}));

vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (renderer: unknown, props: CapturedOverlay) => {
    capturedOverlays.push(props);
    const loadSource = String(props.load);
    if (loadSource.includes('AccountButtonDesktopMenu')) {
      if (renderDesktopMenuError) {
        props.error?.(renderer, vi.fn(), {
          error: new Error('load failed'),
          isChunkError: desktopMenuIsChunkError,
          reload: vi.fn()
        });
      } else if (renderDesktopMenuFallback) {
        props.fallback?.(renderer);
      } else {
        props.children?.(renderer, desktopMenuHolder.component);
      }
      return;
    }
    if (loadSource.includes('AccountPanel')) {
      if (renderPanelInOverlay) {
        props.children?.(renderer, (_r: unknown, panelProps: CapturedPanelProps) => {
          capturedPanelProps = panelProps;
        });
      } else if (renderFallbackInOverlay) {
        props.fallback?.(renderer);
      }
    }
  }
}));

import { initialsOf } from '#lib/components/v2/AccountAvatar.svelte';
import AccountButton from '#lib/components/v2/AccountButton.svelte';
import AccountButtonDesktopMenu from '#lib/components/v2/AccountButtonDesktopMenu.svelte';

desktopMenuHolder.component = AccountButtonDesktopMenu;

describe('AccountAvatar', () => {
  it('computes two-letter uppercase initials from display name or email fallback', () => {
    expect(initialsOf('Alice Example', 'alice@example.com')).toBe('AL');
    expect(initialsOf('  bob  ', 'other@example.com')).toBe('BO');
    expect(initialsOf('   ', 'charlie@example.com')).toBe('CH');
    expect(initialsOf(null, 'dana@example.com')).toBe('DA');
    expect(initialsOf(undefined, 'evan@example.com')).toBe('EV');
  });
});

describe('AccountButton lazy overlay boundaries and focus handoff', () => {
  beforeEach(() => {
    mobileFlag = false;
    canSetServerFlag = true;
    pipelineRunningFlag = false;
    inboxCountFlag = 0;
    storageDialogOpen = false;
    renderPanelInOverlay = false;
    renderFallbackInOverlay = false;
    renderDesktopMenuFallback = false;
    renderDesktopMenuError = false;
    desktopMenuIsChunkError = false;
    capturedOverlays = [];
    capturedOnCloseAutoFocus = undefined;
    capturedPanelProps = undefined;
  });

  it('renders the desktop avatar trigger without activating AccountPanel or ChangeServerDialogs on initial paint', () => {
    const { body } = render(AccountButton, { props: { class: 'ml-1' } });

    expect(body).toContain('aria-label="Account: Alice Example"');
    expect(body).toContain('>AL</span>');
    expect(capturedOverlays).toHaveLength(3);
    const desktopMenuOverlay = capturedOverlays.find((o) =>
      String(o.load).includes('AccountButtonDesktopMenu')
    )!;
    const panelOverlay = capturedOverlays.find((o) => String(o.load).includes('AccountPanel'))!;
    const serverOverlay = capturedOverlays.find((o) =>
      String(o.load).includes('ChangeServerDialogs')
    )!;
    expect(desktopMenuOverlay.active).toBe(true);
    expect(desktopMenuOverlay.keepMounted).toBe(true);
    expect(desktopMenuOverlay.fallback).toBeTypeOf('function');
    expect(panelOverlay.active).toBe(false);
    expect(panelOverlay.keepMounted).toBe(true);
    expect(panelOverlay.fallback).toBeTypeOf('function');
    expect(serverOverlay.active).toBe(false);
    expect(serverOverlay.keepMounted).toBe(true);
  });

  it('renders the lightweight desktop avatar fallback button while AccountButtonDesktopMenu is loading', () => {
    renderDesktopMenuFallback = true;
    const { body } = render(AccountButton, { props: { class: 'ml-1' } });

    expect(body).toContain('aria-label="Account: Alice Example"');
    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('>AL</span>');
  });

  it('keeps the desktop avatar button mounted on AccountButtonDesktopMenu load failure and surfaces Reload app for chunk errors', () => {
    renderDesktopMenuError = true;
    desktopMenuIsChunkError = false;
    const transient = render(AccountButton, { props: { class: 'ml-1' } });

    expect(transient.body).toContain('aria-label="Account: Alice Example"');
    expect(transient.body).toContain('aria-haspopup="menu"');
    expect(transient.body).toContain('>AL</span>');
    expect(transient.body).not.toContain('Reload app');

    desktopMenuIsChunkError = true;
    const stale = render(AccountButton, { props: { class: 'ml-1' } });

    expect(stale.body).toContain('aria-label="Account: Alice Example"');
    expect(stale.body).toContain('>AL</span>');
    expect(stale.body).toContain('Reload app');
  });

  it('renders a minimal accessible loading fallback while AccountPanel is fetching', () => {
    renderFallbackInOverlay = true;
    const { body } = render(AccountButton, { props: {} });

    expect(body).toContain('role="status"');
    expect(body).toContain('aria-live="polite"');
    expect(body).toContain('Loading account…');
  });

  it('renders the mobile avatar trigger and status indicator without loading overlays', () => {
    mobileFlag = true;
    pipelineRunningFlag = true;

    const { body } = render(AccountButton, { props: {} });

    expect(body).toContain('aria-label="Account: Alice Example, pipeline running"');
    expect(body).toContain('aria-haspopup="dialog"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('data-mh-account-status="running"');
    expect(body).toContain('>AL</span>');
    expect(capturedOverlays).toHaveLength(2);
    expect(capturedOverlays.every((overlay) => !overlay.active)).toBe(true);
  });

  it('skips return-to-trigger focus only when handing off to Storage or Change server', () => {
    renderPanelInOverlay = true;
    const { body } = render(AccountButton, { props: {} });
    expect(body).toContain('>AL</span>');
    expect(capturedOnCloseAutoFocus).toBeTypeOf('function');
    expect(capturedPanelProps).toBeDefined();
    expect(capturedPanelProps!.presentation).toBe('menu');

    // Normal close does not suppress auto-focus return.
    const normalClose = { preventDefault: vi.fn() } as unknown as Event;
    capturedOnCloseAutoFocus!(normalClose);
    expect(normalClose.preventDefault).not.toHaveBeenCalled();

    // Handing off to Storage opens the storage dialog and suppresses focus return once.
    capturedPanelProps!.onstorage();
    expect(storageDialogOpen).toBe(true);
    const storageClose = { preventDefault: vi.fn() } as unknown as Event;
    capturedOnCloseAutoFocus!(storageClose);
    expect(storageClose.preventDefault).toHaveBeenCalledOnce();

    // Subsequent normal close restores focus again.
    const nextClose = { preventDefault: vi.fn() } as unknown as Event;
    capturedOnCloseAutoFocus!(nextClose);
    expect(nextClose.preventDefault).not.toHaveBeenCalled();

    // Handing off to Change server suppresses focus return once.
    capturedPanelProps!.onchangeserver();
    const serverClose = { preventDefault: vi.fn() } as unknown as Event;
    capturedOnCloseAutoFocus!(serverClose);
    expect(serverClose.preventDefault).toHaveBeenCalledOnce();
  });
});

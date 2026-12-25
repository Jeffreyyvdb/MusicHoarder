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

type CapturedLazyDropdownProps = {
  open?: boolean;
  triggerRef?: HTMLElement | null;
  trigger?: (renderer: unknown, args: { props: Record<string, unknown> }) => void;
  content?: (renderer: unknown, mod: unknown, anchor: unknown) => void;
  error?: (
    renderer: unknown,
    retry: () => void,
    info: { error: unknown; isChunkError: boolean; updateReady: boolean; reload: () => void },
    props: Record<string, unknown>
  ) => void;
};

let capturedOverlays: CapturedOverlay[] = [];
let capturedOnCloseAutoFocus: ((event: Event) => void) | undefined;
let capturedPanelProps: CapturedPanelProps | undefined;
let capturedDesktopTriggerProps: Record<string, unknown> | undefined;
let renderPanelInOverlay = false;
let renderFallbackInOverlay = false;
let renderDesktopMenuError = false;
let desktopMenuIsChunkError = false;
let storageDialogOpen = false;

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

const mockDropdownMenu = {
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
};

vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => mockDropdownMenu);

vi.mock('#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte', () => ({
  default: (renderer: unknown, props: CapturedLazyDropdownProps) => {
    const triggerProps: Record<string, unknown> = {
      'aria-haspopup': 'menu',
      'aria-expanded': Boolean(props.open),
      onclick: vi.fn(),
      onkeydown: vi.fn()
    };
    capturedDesktopTriggerProps = triggerProps;
    if (renderDesktopMenuError) {
      props.error?.(
        renderer,
        vi.fn(),
        {
          error: new Error('load failed'),
          isChunkError: desktopMenuIsChunkError,
          updateReady: false,
          reload: vi.fn()
        },
        triggerProps
      );
      return;
    }
    props.trigger?.(renderer, { props: triggerProps });
    props.content?.(renderer, mockDropdownMenu, null);
  }
}));

vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (renderer: unknown, props: CapturedOverlay) => {
    capturedOverlays.push(props);
    const loadSource = String(props.load);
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
    renderDesktopMenuError = false;
    desktopMenuIsChunkError = false;
    capturedOverlays = [];
    capturedOnCloseAutoFocus = undefined;
    capturedPanelProps = undefined;
    capturedDesktopTriggerProps = undefined;
  });

  it('renders the desktop avatar button through LazyDropdownMenu with menu ARIA attributes', () => {
    const { body } = render(AccountButton, { props: { class: 'ml-1' } });

    expect(body).toContain('aria-label="Account: Alice Example"');
    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('>AL</span>');
    expect(capturedDesktopTriggerProps).toBeDefined();
  });

  it('keeps the desktop avatar button mounted on LazyDropdownMenu load failure and surfaces Reload app for chunk errors', () => {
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
    expect(stale.body).toContain('aria-haspopup="menu"');
    expect(stale.body).toContain('>AL</span>');
    expect(stale.body).toContain('Reload app');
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

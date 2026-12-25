import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

let mobileFlag = false;
let boundTriggerRef: HTMLElement | null = null;
const captured: {
  changeServerDialogs?: unknown;
  dialogClose?: (event: Event) => void;
  alertDialogClose?: (event: Event) => void;
} = {};

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    data: {
      user: {
        id: 'u1',
        displayName: 'Alex',
        email: 'alex@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: []
      }
    },
    url: new URL('https://music.example.com/overview')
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
  canSetServer: () => true,
  changeServer: vi.fn(),
  setServer: vi.fn()
}));

vi.mock('#lib/stores/nav-badges.svelte.ts', () => ({
  inboxBadgeCount: () => 0
}));

vi.mock('#lib/stores/pipeline-overlay.svelte.ts', () => ({
  pipelineOverlay: { isAnyRunning: false }
}));

vi.mock('#lib/stores/storage-usage.svelte.ts', () => ({
  storageUsage: { dialogOpen: false }
}));

vi.mock('#lib/components/v2/AccountAvatar.svelte', () => ({
  avatar: () => {}
}));

vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (
    renderer: unknown,
    props?: { children?: (r: unknown, component: unknown) => void; load?: () => Promise<unknown> }
  ) => {
    if (String(props?.load).includes('ChangeServerDialogs')) {
      props?.children?.(renderer, captured.changeServerDialogs);
    }
  }
}));

vi.mock('#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte', () => ({
  default: (
    renderer: unknown,
    props?: {
      triggerRef?: HTMLElement | null;
      trigger?: (r: unknown, args: { props: Record<string, unknown> }) => void;
    }
  ) => {
    if (props && props.triggerRef !== boundTriggerRef) props.triggerRef = boundTriggerRef;
    props?.trigger?.(renderer, { props: {} });
  }
}));

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  };
  return { Root: PassThrough, Action: PassThrough };
});

vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  };
  return {
    Root: PassThrough,
    Trigger: (
      renderer: unknown,
      props?: { ref?: HTMLElement | null; children?: (r: unknown) => void }
    ) => {
      if (props && props.ref !== boundTriggerRef) props.ref = boundTriggerRef;
      props?.children?.(renderer);
    },
    Content: PassThrough
  };
});

vi.mock('#lib/components/ui/dialog/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  };
  return {
    Root: PassThrough,
    Content: (
      renderer: unknown,
      props?: { onCloseAutoFocus?: (event: Event) => void; children?: (r: unknown) => void }
    ) => {
      captured.dialogClose = props?.onCloseAutoFocus;
      props?.children?.(renderer);
    },
    Header: PassThrough,
    Title: PassThrough,
    Description: PassThrough,
    Footer: PassThrough
  };
});

vi.mock('#lib/components/ui/alert-dialog/index.ts', () => {
  const PassThrough = (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  };
  return {
    Root: PassThrough,
    Content: (
      renderer: unknown,
      props?: { onCloseAutoFocus?: (event: Event) => void; children?: (r: unknown) => void }
    ) => {
      captured.alertDialogClose = props?.onCloseAutoFocus;
      props?.children?.(renderer);
    },
    Header: PassThrough,
    Title: PassThrough,
    Description: PassThrough,
    Footer: PassThrough,
    Cancel: PassThrough,
    Action: PassThrough
  };
});

vi.mock('#lib/components/ui/button/index.ts', () => ({
  Button: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

vi.mock('#lib/components/ui/input/index.ts', () => ({
  Input: () => {}
}));

vi.mock('#lib/components/ui/label/index.ts', () => ({
  Label: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

const changeServerDialogsModule = (await import('./ChangeServerDialogs.svelte')) as unknown as {
  default: typeof import('./ChangeServerDialogs.svelte').default;
  SERVER_ERROR_MESSAGES: Record<string, string>;
  announceServerError: (message: string) => string;
  resolveServerErrorMessage: (failure: unknown) => string;
};
captured.changeServerDialogs = changeServerDialogsModule.default;
const { SERVER_ERROR_MESSAGES, announceServerError, resolveServerErrorMessage } =
  changeServerDialogsModule;

const { default: AccountButton } = await import('./AccountButton.svelte');

function makeFakeTrigger(isConnected: boolean) {
  return {
    isConnected,
    focus: vi.fn()
  } as unknown as HTMLElement & { focus: ReturnType<typeof vi.fn> };
}

beforeEach(() => {
  mobileFlag = false;
  boundTriggerRef = null;
  captured.dialogClose = undefined;
  captured.alertDialogClose = undefined;
  liveAnnouncer.reset();
});

afterEach(() => {
  vi.restoreAllMocks();
  liveAnnouncer.reset();
});

function renderWithTrigger(trigger: HTMLElement | null) {
  boundTriggerRef = trigger;
  captured.dialogClose = undefined;
  captured.alertDialogClose = undefined;
  const { body } = render(AccountButton);
  return {
    body,
    dialogClose: captured.dialogClose as ((event: Event) => void) | undefined,
    alertDialogClose: captured.alertDialogClose as ((event: Event) => void) | undefined
  };
}

describe('AccountButton server dialog focus restoration', () => {
  it('restores focus to a connected trigger with preventScroll on Dialog and AlertDialog close', () => {
    const trigger = makeFakeTrigger(true);
    const { body, dialogClose, alertDialogClose } = renderWithTrigger(trigger);
    expect(body).toContain('Change server');
    expect(dialogClose).toBeTypeOf('function');
    expect(alertDialogClose).toBeTypeOf('function');

    const dialogCloseEvent = { preventDefault: vi.fn() } as unknown as Event;
    dialogClose?.(dialogCloseEvent);
    expect(dialogCloseEvent.preventDefault).toHaveBeenCalledTimes(1);
    expect(trigger.focus).toHaveBeenCalledTimes(1);
    expect(trigger.focus).toHaveBeenLastCalledWith({ preventScroll: true });

    const alertCloseEvent = { preventDefault: vi.fn() } as unknown as Event;
    alertDialogClose?.(alertCloseEvent);
    expect(alertCloseEvent.preventDefault).toHaveBeenCalledTimes(1);
    expect(trigger.focus).toHaveBeenCalledTimes(2);
    expect(trigger.focus).toHaveBeenLastCalledWith({ preventScroll: true });
  });

  it('skips focus restoration when the bound trigger is disconnected or null', () => {
    const disconnected = makeFakeTrigger(false);
    const first = renderWithTrigger(disconnected);
    expect(first.body).toContain('Change server');
    expect(first.dialogClose).toBeTypeOf('function');
    expect(first.alertDialogClose).toBeTypeOf('function');

    const dialogCloseEvent = { preventDefault: vi.fn() } as unknown as Event;
    first.dialogClose?.(dialogCloseEvent);
    expect(dialogCloseEvent.preventDefault).not.toHaveBeenCalled();
    expect(disconnected.focus).not.toHaveBeenCalled();

    const alertCloseEvent = { preventDefault: vi.fn() } as unknown as Event;
    first.alertDialogClose?.(alertCloseEvent);
    expect(alertCloseEvent.preventDefault).not.toHaveBeenCalled();
    expect(disconnected.focus).not.toHaveBeenCalled();

    const second = renderWithTrigger(null);
    expect(second.body).toContain('Change server');
    expect(second.dialogClose).toBeTypeOf('function');
    expect(second.alertDialogClose).toBeTypeOf('function');

    const nullCloseEvent = { preventDefault: vi.fn() } as unknown as Event;
    second.dialogClose?.(nullCloseEvent);
    second.alertDialogClose?.(nullCloseEvent);
    expect(nullCloseEvent.preventDefault).not.toHaveBeenCalled();
  });
});

describe('AccountButton server error live announcements', () => {
  it('maps connection failures and announces them assertively through liveAnnouncer', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');

    const unreachable = announceServerError(resolveServerErrorMessage({ code: 'unreachable' }));
    expect(unreachable).toBe(SERVER_ERROR_MESSAGES.unreachable);
    expect(liveAnnouncer.assertiveMessage).toBe(SERVER_ERROR_MESSAGES.unreachable);

    const notMh = announceServerError(resolveServerErrorMessage({ code: 'not_musichoarder' }));
    expect(notMh).toBe(SERVER_ERROR_MESSAGES.not_musichoarder);
    expect(liveAnnouncer.assertiveMessage).toBe(SERVER_ERROR_MESSAGES.not_musichoarder);

    const localNetwork = announceServerError(resolveServerErrorMessage({ code: 'local_network' }));
    expect(localNetwork).toBe(SERVER_ERROR_MESSAGES.local_network);
    expect(liveAnnouncer.assertiveMessage).toBe(SERVER_ERROR_MESSAGES.local_network);

    const publicHttp = announceServerError(resolveServerErrorMessage({ code: 'public_http' }));
    expect(publicHttp).toBe(SERVER_ERROR_MESSAGES.public_http);
    expect(liveAnnouncer.assertiveMessage).toBe(SERVER_ERROR_MESSAGES.public_http);

    const fallback = announceServerError(resolveServerErrorMessage(new Error('network down')));
    expect(fallback).toBe(SERVER_ERROR_MESSAGES.unreachable);
    expect(liveAnnouncer.assertiveMessage).toBe(SERVER_ERROR_MESSAGES.unreachable);

    expect(spy).toHaveBeenCalledTimes(5);
    for (const call of spy.mock.calls) {
      expect(call[1]).toEqual({
        politeness: 'assertive',
        channel: 'server-switcher-error'
      });
    }
  });
});

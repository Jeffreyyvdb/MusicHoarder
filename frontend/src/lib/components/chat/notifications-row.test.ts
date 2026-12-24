import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

const pageState = {
  data: {
    user: {
      id: 'user-1',
      email: 'alex@example.com',
      displayName: 'Alex',
      role: 'Member' as const,
      isAdmin: false
    }
  },
  url: new URL('https://music.example/chats')
};

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/state', () => ({ page: pageState }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('#lib/api-client.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api-client.ts')>();
  return {
    ...actual,
    listAccounts: vi.fn().mockResolvedValue([]),
    fetchChatPeople: vi.fn().mockResolvedValue([]),
    sendTestPush: vi.fn().mockResolvedValue({ subscriptions: 1, delivered: 1 }),
    startChatConversation: vi.fn()
  };
});
vi.mock('#lib/push/web-push.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/push/web-push.ts')>();
  return {
    ...actual,
    pushState: vi.fn().mockResolvedValue('unsupported'),
    enablePush: vi.fn().mockResolvedValue('on'),
    disablePush: vi.fn().mockResolvedValue(undefined)
  };
});

const { default: NotificationsRow } = await import('./NotificationsRow.svelte');
const { default: ChatsV2 } = await import('./ChatsV2.svelte');

describe('NotificationsRow', () => {
  it('hides the banner when external status is on or unsupported', () => {
    const onRender = render(NotificationsRow, {
      props: { userId: 'user-1', status: 'on' }
    });
    expect(onRender.body).not.toContain('Turn on notifications');

    const unsupportedRender = render(NotificationsRow, {
      props: { userId: 'user-1', status: 'unsupported' }
    });
    expect(unsupportedRender.body).not.toContain('Turn on notifications');
  });
});

describe('ChatsV2 More menu gating', () => {
  beforeEach(() => {
    pageState.data.user = {
      id: 'user-1',
      email: 'alex@example.com',
      displayName: 'Alex',
      role: 'Member',
      isAdmin: false
    };
  });

  it('omits the More menu trigger and New message button in demo mode', () => {
    pageState.data.user = {
      id: 'demo-1',
      email: 'demo@example.com',
      displayName: 'Demo',
      role: 'Demo' as unknown as 'Member',
      isAdmin: false
    };

    const { body } = render(ChatsV2, { props: {} });

    expect(body).toContain('Chat is off for the demo');
    expect(body).not.toContain('aria-label="More"');
    expect(body).not.toContain('aria-label="New message"');
  });
});

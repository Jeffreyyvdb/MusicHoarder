import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

const pageState = {
  data: {
    user: {
      id: 'demo-1',
      email: 'demo@example.com',
      displayName: 'Demo',
      role: 'Demo' as const,
      isAdmin: false
    }
  },
  url: new URL('https://music.example/chats')
};

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/state', () => ({ page: pageState }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));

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

describe('ChatsV2 demo gating', () => {
  it('omits the New message button in demo mode', () => {
    const { body } = render(ChatsV2, { props: {} });

    expect(body).toContain('Chat is off for the demo');
    expect(body).not.toContain('aria-label="New message"');
  });
});

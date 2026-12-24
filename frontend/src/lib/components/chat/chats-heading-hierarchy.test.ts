import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';

let mobileViewport = false;

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/chats/conv-1'),
    data: {
      user: {
        id: 'u1',
        email: 'user@example.com',
        role: 'Member',
        isAdmin: false,
        capabilities: []
      }
    }
  }
}));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mobileViewport;
    }
  }
}));

const { default: ChatsV2 } = await import('./ChatsV2.svelte');

describe('ChatsV2 and ChatThread heading hierarchy', () => {
  beforeEach(() => {
    mobileViewport = false;
  });

  it('renders h1 for Chats list and h2 for active ChatThread in desktop split-pane mode', () => {
    mobileViewport = false;
    const { body } = render(ChatsV2, { props: { conversationId: 'conv-1' } });

    const h1Matches = body.match(/<h1\b[^>]*>[\s\S]*?<\/h1>/g) ?? [];
    const h2Matches = body.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/g) ?? [];

    expect(h1Matches).toHaveLength(1);
    expect(h1Matches[0]).toContain('Chats');
    expect(h2Matches).toHaveLength(1);
    expect(h2Matches[0]).toContain('Chat');
  });

  it('renders a single h1 for active ChatThread in compact mobile mode', () => {
    mobileViewport = true;
    const { body } = render(ChatsV2, { props: { conversationId: 'conv-1' } });

    const h1Matches = body.match(/<h1\b[^>]*>[\s\S]*?<\/h1>/g) ?? [];
    const h2Matches = body.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/g) ?? [];

    expect(h1Matches).toHaveLength(1);
    expect(h1Matches[0]).toContain('Chat');
    expect(h2Matches).toHaveLength(0);
  });
});

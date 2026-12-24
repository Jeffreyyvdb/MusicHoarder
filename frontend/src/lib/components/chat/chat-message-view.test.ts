import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ChatMessage } from '#lib/api-client.ts';

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));

const { default: ChatMessageView } = await import('./ChatMessageView.svelte');

function makeMessage(overrides: Partial<ChatMessage> = {}): ChatMessage {
  return {
    id: 1,
    conversationId: 'conv-1',
    senderId: 'user-1',
    mine: true,
    kind: 'text',
    text: 'Check out this track',
    createdAtUtc: '2026-12-08T10:00:00Z',
    ...overrides
  };
}

describe('ChatMessageView', () => {
  it('announces You for sent message runs and applies forced-colors border styling', () => {
    const { body } = render(ChatMessageView, {
      props: {
        message: makeMessage({ mine: true }),
        senderName: 'Alex',
        continues: false
      }
    });

    expect(body).toContain('<span class="sr-only">You:</span>');
    expect(body).toContain('forced-colors:border-2');
  });

  it('announces peer display name for received message runs', () => {
    const { body } = render(ChatMessageView, {
      props: {
        message: makeMessage({ mine: false }),
        senderName: 'Alex',
        continues: false
      }
    });

    expect(body).toContain('<span class="sr-only">Alex:</span>');
    expect(body).toContain('forced-colors:border-dashed');
  });

  it('omits repetitive sr-only sender label on continued messages in a run', () => {
    const { body } = render(ChatMessageView, {
      props: {
        message: makeMessage({ mine: false }),
        senderName: 'Alex',
        continues: true
      }
    });

    expect(body).not.toContain('sr-only');
  });
});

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

  it('renders a shared touch-visible reply button with fine-pointer hover reveal when onreply is set', () => {
    const { body } = render(ChatMessageView, {
      props: {
        message: makeMessage({ mine: false }),
        senderName: 'Alex',
        onreply: vi.fn()
      }
    });

    expect(body).toContain('data-slot="button"');
    expect(body).not.toContain('pointer-coarse:sr-only');
    expect(body).toContain('pointer-coarse:size-11');
    expect(body).toContain('pointer-fine:opacity-0');
    expect(body).toContain('aria-label="Reply to Alex"');
  });

  it('uses the sent-message reply label and reserves card width when onreply is set', () => {
    const { body } = render(ChatMessageView, {
      props: {
        message: makeMessage({
          mine: true,
          share: {
            token: 'tok-1',
            songId: 42,
            scope: 'Song',
            title: 'Midnight Echo',
            artist: 'The Waves',
            hasCover: false,
            ownedByViewer: false,
            revoked: false
          },
          link: {
            url: 'https://open.spotify.com/track/123',
            provider: 'spotify',
            kind: 'track',
            title: 'Midnight Echo',
            subtitle: 'The Waves'
          }
        }),
        senderName: 'Alex',
        onreply: vi.fn()
      }
    });

    expect(body).toContain('aria-label="Reply to your message"');
    expect(body).toContain('w-[min(calc(100cqw-3.25rem),24rem)]');
  });
});

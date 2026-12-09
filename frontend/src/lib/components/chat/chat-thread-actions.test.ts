import { describe, expect, it, vi } from 'vitest';
import type { ChatMessage } from '#lib/api-client.ts';
import { createChatThreadActions } from './chat-thread-actions.ts';

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeMessage(id: number, conversationId: string, text: string): ChatMessage {
  return {
    id,
    conversationId,
    senderId: 'user-1',
    mine: true,
    kind: 'text',
    text,
    createdAtUtc: '2026-12-09T10:00:00Z'
  };
}

describe('createChatThreadActions', () => {
  it('ignores loadOlder response, scroll adjustment, and error after switching threads', async () => {
    let conversationId = 'conv-a';
    let messages: ChatMessage[] = [makeMessage(10, 'conv-a', 'A latest')];
    let hasMore = true;
    let loadingOlder = false;
    const scroller = { scrollHeight: 500, scrollTop: 100 };
    const toastError = vi.fn();

    const olderReq = deferred<{ messages: ChatMessage[]; hasMore: boolean }>();

    const actions = createChatThreadActions({
      getConversationId: () => conversationId,
      getMessages: () => messages,
      setMessages: (next) => {
        messages = next;
      },
      setHasMore: (next) => {
        hasMore = next;
      },
      isLoadingOlder: () => loadingOlder,
      setLoadingOlder: (next) => {
        loadingOlder = next;
      },
      isSending: () => false,
      setSending: vi.fn(),
      getText: () => '',
      setText: vi.fn(),
      getReplyTo: () => null,
      setReplyTo: vi.fn(),
      getScroller: () => scroller,
      fetchMessages: () => olderReq.promise,
      sendMessage: vi.fn(),
      refreshConversations: vi.fn(),
      resizeField: vi.fn(),
      scrollToBottom: vi.fn(),
      toastError,
      waitTick: async () => {}
    });

    const p = actions.loadOlder();
    expect(loadingOlder).toBe(true);

    // Switch to conv-b (openConversation resets thread state & busy flags).
    conversationId = 'conv-b';
    messages = [makeMessage(20, 'conv-b', 'B latest')];
    hasMore = false;
    loadingOlder = false;

    // Now conv-a's older page resolves late.
    olderReq.resolve({
      messages: [makeMessage(5, 'conv-a', 'A older')],
      hasMore: true
    });
    await p;

    expect(messages.map((m) => m.id)).toEqual([20]);
    expect(hasMore).toBe(false);
    expect(scroller.scrollTop).toBe(100);
    expect(toastError).not.toHaveBeenCalled();
  });

  it('preserves new thread composer draft and still refreshes chatStore when send resolves after thread switch', async () => {
    let conversationId = 'conv-a';
    let messages: ChatMessage[] = [makeMessage(10, 'conv-a', 'A latest')];
    let sending = false;
    let text = 'Message for A';
    let replyTo: ChatMessage | null = makeMessage(9, 'conv-a', 'Quoted in A');

    const refreshConversations = vi.fn();
    const resizeField = vi.fn();
    const scrollToBottom = vi.fn();
    const toastError = vi.fn();
    const sendReq = deferred<ChatMessage>();

    const actions = createChatThreadActions({
      getConversationId: () => conversationId,
      getMessages: () => messages,
      setMessages: (next) => {
        messages = next;
      },
      setHasMore: vi.fn(),
      isLoadingOlder: () => false,
      setLoadingOlder: vi.fn(),
      isSending: () => sending,
      setSending: (next) => {
        sending = next;
      },
      getText: () => text,
      setText: (next) => {
        text = next;
      },
      getReplyTo: () => replyTo,
      setReplyTo: (next) => {
        replyTo = next;
      },
      getScroller: () => null,
      fetchMessages: vi.fn(),
      sendMessage: () => sendReq.promise,
      refreshConversations,
      resizeField,
      scrollToBottom,
      toastError,
      waitTick: async () => {}
    });

    const p = actions.send();
    expect(sending).toBe(true);

    // User switches to conv-b, openConversation resets sending, and user types a draft in conv-b.
    conversationId = 'conv-b';
    messages = [makeMessage(20, 'conv-b', 'B latest')];
    sending = false;
    text = 'Draft for B';
    replyTo = makeMessage(20, 'conv-b', 'Quoted in B');

    // Original send in conv-a completes.
    sendReq.resolve(makeMessage(11, 'conv-a', 'Message for A'));
    await p;

    expect(refreshConversations).toHaveBeenCalledTimes(1);
    expect(text).toBe('Draft for B');
    expect(replyTo?.id).toBe(20);
    expect(messages.map((m) => m.id)).toEqual([20]);
    expect(resizeField).not.toHaveBeenCalled();
    expect(scrollToBottom).not.toHaveBeenCalled();
    expect(toastError).not.toHaveBeenCalled();
    expect(sending).toBe(false);
  });

  it('suppresses stale send error toast and preserves new thread sending flag after thread switch', async () => {
    let conversationId = 'conv-a';
    let sending = false;
    const toastError = vi.fn();
    const sendReq = deferred<ChatMessage>();

    const actions = createChatThreadActions({
      getConversationId: () => conversationId,
      getMessages: () => [],
      setMessages: vi.fn(),
      setHasMore: vi.fn(),
      isLoadingOlder: () => false,
      setLoadingOlder: vi.fn(),
      isSending: () => sending,
      setSending: (next) => {
        sending = next;
      },
      getText: () => 'Hello A',
      setText: vi.fn(),
      getReplyTo: () => null,
      setReplyTo: vi.fn(),
      getScroller: () => null,
      fetchMessages: vi.fn(),
      sendMessage: () => sendReq.promise,
      refreshConversations: vi.fn(),
      resizeField: vi.fn(),
      scrollToBottom: vi.fn(),
      toastError,
      waitTick: async () => {}
    });

    const p = actions.send();
    conversationId = 'conv-b';
    // Simulate conv-b currently sending its own message.
    sending = true;

    sendReq.reject(new Error('Network error in A'));
    await p;

    expect(toastError).not.toHaveBeenCalled();
    expect(sending).toBe(true);
  });
});

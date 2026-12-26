import { describe, expect, it, vi } from 'vitest';
import type { ChatMessage } from '#lib/api-client.ts';
import {
  createChatThreadActions,
  createShowMessage,
  type ChatMessageTarget
} from './chat-thread-actions.ts';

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
    expect(scrollToBottom).not.toHaveBeenCalled();
    expect(toastError).not.toHaveBeenCalled();
    expect(sending).toBe(false);
  });

  it('keeps what was typed and picked in the same thread while the message was on its way', async () => {
    const conversationId = 'conv-a';
    let messages: ChatMessage[] = [makeMessage(10, 'conv-a', 'A latest')];
    let sending = false;
    let text = 'Message for A';
    let replyTo: ChatMessage | null = makeMessage(9, 'conv-a', 'Quoted in A');

    const refreshConversations = vi.fn();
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
      scrollToBottom,
      toastError,
      waitTick: async () => {}
    });

    const p = actions.send();
    expect(sending).toBe(true);

    text = 'The next one';
    replyTo = makeMessage(8, 'conv-a', 'Quoted next');

    sendReq.resolve(makeMessage(11, 'conv-a', 'Message for A'));
    await p;

    expect(text).toBe('The next one');
    expect(replyTo?.id).toBe(8);
    expect(messages.map((m) => m.id)).toEqual([10, 11]);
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

function makeTarget() {
  return {
    scrollIntoView: vi.fn<ChatMessageTarget['scrollIntoView']>(),
    focus: vi.fn<ChatMessageTarget['focus']>()
  };
}

describe('createShowMessage', () => {
  it('scrolls into view, focuses with preventScroll, announces politely, and pulses highlight when target is present', async () => {
    const target = makeTarget();
    const announce = vi.fn();
    const toastError = vi.fn();
    let highlightId: number | null = null;
    const clearCallbacks: (() => void)[] = [];

    const showMessage = createShowMessage({
      getConversationId: () => 'conv-a',
      getMessages: () => [
        { ...makeMessage(1, 'conv-a', 'Check out this album'), mine: false },
        makeMessage(2, 'conv-a', 'Listening now!')
      ],
      getHasMore: () => false,
      getTitle: () => 'Alex',
      loadOlder: vi.fn(),
      waitTick: async () => {},
      getTargetElement: (id) => (id === 1 ? target : null),
      prefersReducedMotion: () => false,
      getHighlightId: () => highlightId,
      setHighlightId: (next) => {
        highlightId = next;
      },
      toastError,
      announce,
      scheduleClearHighlight: (cb) => {
        clearCallbacks.push(cb);
      }
    });

    await showMessage(1);

    expect(target.scrollIntoView).toHaveBeenCalledWith({ block: 'center', behavior: 'smooth' });
    expect(target.focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(announce).toHaveBeenCalledWith('Jumped to message from Alex: Check out this album', {
      politeness: 'polite',
      channel: 'chat-quote-jump'
    });
    expect(toastError).not.toHaveBeenCalled();
    expect(highlightId).toBe(1);

    expect(clearCallbacks).toHaveLength(1);
    clearCallbacks[0]();
    expect(highlightId).toBeNull();
  });

  it('announces assertively alongside toast.error and does not move focus when target is missing', async () => {
    const target = makeTarget();
    const announce = vi.fn();
    const toastError = vi.fn();
    let highlightId: number | null = null;

    const showMessage = createShowMessage({
      getConversationId: () => 'conv-a',
      getMessages: () => [makeMessage(2, 'conv-a', 'Latest message')],
      getHasMore: () => false,
      getTitle: () => 'Alex',
      loadOlder: vi.fn(),
      waitTick: async () => {},
      getTargetElement: () => null,
      prefersReducedMotion: () => true,
      getHighlightId: () => highlightId,
      setHighlightId: (next) => {
        highlightId = next;
      },
      toastError,
      announce
    });

    await showMessage(999);

    expect(target.focus).not.toHaveBeenCalled();
    expect(toastError).toHaveBeenCalledWith('That message is no longer here.');
    expect(announce).toHaveBeenCalledWith('That message is no longer here.', {
      politeness: 'assertive',
      channel: 'chat-quote-jump'
    });
    expect(highlightId).toBeNull();
  });

  it('cancels pagination, focus, and announcement when switching threads mid-jump', async () => {
    let conversationId = 'conv-a';
    let messages: ChatMessage[] = [makeMessage(10, 'conv-a', 'Latest')];
    let hasMore = true;
    const target = makeTarget();
    const announce = vi.fn();
    const toastError = vi.fn();
    let highlightId: number | null = null;
    const loadOlderReq = deferred<undefined>();

    const showMessage = createShowMessage({
      getConversationId: () => conversationId,
      getMessages: () => messages,
      getHasMore: () => hasMore,
      getTitle: () => 'Alex',
      loadOlder: async () => {
        await loadOlderReq.promise;
        messages = [makeMessage(5, 'conv-a', 'Older'), ...messages];
        hasMore = false;
      },
      waitTick: async () => {},
      getTargetElement: (id) => (messages.some((m) => m.id === id) ? target : null),
      prefersReducedMotion: () => false,
      getHighlightId: () => highlightId,
      setHighlightId: (next) => {
        highlightId = next;
      },
      toastError,
      announce
    });

    const jumpPromise = showMessage(5);
    conversationId = 'conv-b';
    loadOlderReq.resolve(undefined);
    await jumpPromise;

    expect(target.scrollIntoView).not.toHaveBeenCalled();
    expect(target.focus).not.toHaveBeenCalled();
    expect(announce).not.toHaveBeenCalled();
    expect(toastError).not.toHaveBeenCalled();
    expect(highlightId).toBeNull();
  });

  it('cancels an older rapid jump so only the latest quote jump focuses and announces', async () => {
    let messages: ChatMessage[] = [makeMessage(10, 'conv-a', 'Latest')];
    let hasMore = true;
    let loadingOlder = false;
    const targets = new Map<number, ReturnType<typeof makeTarget>>([
      [3, makeTarget()],
      [5, makeTarget()]
    ]);
    const announce = vi.fn();
    const toastError = vi.fn();
    let highlightId: number | null = null;
    const firstPage = deferred<{ messages: ChatMessage[]; hasMore: boolean }>();

    const actions = createChatThreadActions({
      getConversationId: () => 'conv-a',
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
      getScroller: () => null,
      fetchMessages: () => firstPage.promise,
      sendMessage: vi.fn(),
      refreshConversations: vi.fn(),
      scrollToBottom: vi.fn(),
      toastError,
      waitTick: async () => {}
    });

    const showMessage = createShowMessage({
      getConversationId: () => 'conv-a',
      getMessages: () => messages,
      getHasMore: () => hasMore,
      getTitle: () => 'Alex',
      loadOlder: () => actions.loadOlder(),
      waitTick: async () => {},
      getTargetElement: (id) =>
        messages.some((m) => m.id === id) ? (targets.get(id) ?? null) : null,
      prefersReducedMotion: () => true,
      getHighlightId: () => highlightId,
      setHighlightId: (next) => {
        highlightId = next;
      },
      toastError,
      announce
    });

    const firstJump = showMessage(3);
    const secondJump = showMessage(5);

    firstPage.resolve({
      messages: [
        { ...makeMessage(3, 'conv-a', 'First quoted'), mine: false },
        { ...makeMessage(5, 'conv-a', 'Second quoted'), mine: true }
      ],
      hasMore: false
    });

    await Promise.all([firstJump, secondJump]);

    expect(targets.get(3)?.focus).not.toHaveBeenCalled();
    expect(targets.get(3)?.scrollIntoView).not.toHaveBeenCalled();
    expect(targets.get(5)?.scrollIntoView).toHaveBeenCalledWith({
      block: 'center',
      behavior: 'auto'
    });
    expect(targets.get(5)?.focus).toHaveBeenCalledWith({ preventScroll: true });
    expect(announce).toHaveBeenCalledTimes(1);
    expect(announce).toHaveBeenCalledWith('Jumped to your message: Second quoted', {
      politeness: 'polite',
      channel: 'chat-quote-jump'
    });
    expect(toastError).not.toHaveBeenCalled();
    expect(highlightId).toBe(5);
  });
});

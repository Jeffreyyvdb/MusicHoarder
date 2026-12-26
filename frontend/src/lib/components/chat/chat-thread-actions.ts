import { quoteJumpAnnouncement } from '#lib/announcements.ts';
import { ApiError, type ChatMessage } from '#lib/api-client.ts';
import { mergeMessages } from '#lib/chat/chat-text.ts';
import type { AnnounceOptions } from '#lib/stores/live-announcer.svelte.ts';

export interface ChatThreadActionDeps {
  getConversationId: () => string;
  getMessages: () => ChatMessage[];
  setMessages: (messages: ChatMessage[]) => void;
  setHasMore: (hasMore: boolean) => void;
  isLoadingOlder: () => boolean;
  setLoadingOlder: (loadingOlder: boolean) => void;
  isSending: () => boolean;
  setSending: (sending: boolean) => void;
  getText: () => string;
  setText: (text: string) => void;
  getReplyTo: () => ChatMessage | null;
  setReplyTo: (replyTo: ChatMessage | null) => void;
  getScroller: () => { scrollHeight: number; scrollTop: number } | null;
  fetchMessages: (
    conversationId: string,
    opts: { before: number }
  ) => Promise<{ messages: ChatMessage[]; hasMore: boolean }>;
  sendMessage: (
    conversationId: string,
    payload: { text: string; replyToId?: number }
  ) => Promise<ChatMessage>;
  refreshConversations: () => void;
  scrollToBottom: () => void;
  toastError: (message: string) => void;
  waitTick: () => Promise<void>;
}

/**
 * Thread-scoped async handlers (`loadOlder` and `send`) for ChatThread.
 * Captures `conversationId` before awaiting network calls so switching threads mid-flight never
 * merges messages into the wrong conversation, clears the new thread's composer, or shows a stale
 * error toast, while still refreshing conversation summaries after a successful send.
 */
export function createChatThreadActions(deps: ChatThreadActionDeps) {
  let olderSeq = 0;
  let inFlightOlder: { id: string; seq: number; promise: Promise<void> } | null = null;

  async function loadOlder(): Promise<void> {
    const id = deps.getConversationId();
    const first = deps.getMessages()[0]?.id;
    if (first == null) return;
    if (deps.isLoadingOlder()) {
      if (inFlightOlder?.id === id) return inFlightOlder.promise;
      return;
    }
    deps.setLoadingOlder(true);
    const el = deps.getScroller();
    const fromBottom = el ? el.scrollHeight - el.scrollTop : 0;
    const seq = ++olderSeq;
    const promise = (async () => {
      try {
        const older = await deps.fetchMessages(id, { before: first });
        if (id !== deps.getConversationId()) return;
        deps.setMessages(mergeMessages(older.messages, deps.getMessages()));
        deps.setHasMore(older.hasMore);
        await deps.waitTick();
        if (id !== deps.getConversationId()) return;
        // Keep the message you were reading where it was.
        if (el) el.scrollTop = el.scrollHeight - fromBottom;
      } catch {
        if (id !== deps.getConversationId()) return;
        deps.toastError('Could not load earlier messages.');
      } finally {
        if (inFlightOlder?.seq === seq) inFlightOlder = null;
        if (id === deps.getConversationId()) deps.setLoadingOlder(false);
      }
    })();
    inFlightOlder = { id, seq, promise };
    return promise;
  }

  async function send(event?: Event): Promise<void> {
    event?.preventDefault();
    const id = deps.getConversationId();
    const typed = deps.getText();
    const replyTo = deps.getReplyTo();
    const body = typed.trim();
    if (!body || deps.isSending()) return;
    deps.setSending(true);
    try {
      const sent = await deps.sendMessage(id, { text: body, replyToId: replyTo?.id });
      deps.refreshConversations();
      if (id !== deps.getConversationId()) return;
      // What was typed or picked while this one was on its way belongs to the next message.
      if (deps.getText() === typed) deps.setText('');
      if (deps.getReplyTo()?.id === replyTo?.id) deps.setReplyTo(null);
      await deps.waitTick();
      if (id !== deps.getConversationId()) return;
      deps.setMessages(mergeMessages(deps.getMessages(), [sent]));
      await deps.waitTick();
      if (id !== deps.getConversationId()) return;
      deps.scrollToBottom();
    } catch (e) {
      if (id !== deps.getConversationId()) return;
      if (e instanceof ApiError && e.code === 'invalid_reply') deps.setReplyTo(null);
      deps.toastError(e instanceof Error ? e.message : 'Could not send the message.');
    } finally {
      if (id === deps.getConversationId()) deps.setSending(false);
    }
  }

  return { loadOlder, send };
}

export interface ChatMessageTarget {
  scrollIntoView: (options?: ScrollIntoViewOptions) => void;
  focus: (options?: FocusOptions) => void;
}

export interface ChatShowMessageDeps {
  getConversationId: () => string;
  getMessages: () => ChatMessage[];
  getHasMore: () => boolean;
  getTitle: () => string;
  loadOlder: () => Promise<void>;
  waitTick: () => Promise<void>;
  getTargetElement: (id: number) => ChatMessageTarget | null;
  prefersReducedMotion: () => boolean;
  getHighlightId: () => number | null;
  setHighlightId: (id: number | null) => void;
  toastError: (message: string) => void;
  announce: (message: string, options: AnnounceOptions) => void;
  scheduleClearHighlight?: (callback: () => void, ms: number) => void;
}

const MISSING_QUOTED_MESSAGE = 'That message is no longer here.';
const QUOTE_JUMP_CHANNEL = 'chat-quote-jump';

/**
 * Scroll to, focus, highlight, and announce the message a quoted reply points to, loading earlier
 * pages until it appears. Guards against both thread switches and rapid consecutive quote jumps so
 * stale pagination loops exit before moving focus or speaking.
 */
export function createShowMessage(deps: ChatShowMessageDeps) {
  let requestSeq = 0;

  return async function showMessage(id: number): Promise<void> {
    const seq = ++requestSeq;
    const threadId = deps.getConversationId();
    const isStale = () => seq !== requestSeq || threadId !== deps.getConversationId();
    const target = () => deps.getTargetElement(id);

    for (let pages = 0; !target() && pages < 20; pages++) {
      if (!deps.getHasMore()) break;
      const beforeFirst = deps.getMessages()[0]?.id;
      await deps.loadOlder();
      await deps.waitTick();
      if (isStale()) return;
      if (!target() && deps.getMessages()[0]?.id === beforeFirst) break;
    }
    if (isStale()) return;

    const el = target();
    if (!el) {
      deps.toastError(MISSING_QUOTED_MESSAGE);
      deps.announce(MISSING_QUOTED_MESSAGE, {
        politeness: 'assertive',
        channel: QUOTE_JUMP_CHANNEL
      });
      return;
    }

    el.scrollIntoView({
      block: 'center',
      behavior: deps.prefersReducedMotion() ? 'auto' : 'smooth'
    });
    el.focus({ preventScroll: true });

    const message = deps.getMessages().find((m) => m.id === id);
    deps.announce(
      message ? quoteJumpAnnouncement(deps.getTitle(), message) : 'Jumped to quoted message.',
      {
        politeness: 'polite',
        channel: QUOTE_JUMP_CHANNEL
      }
    );

    deps.setHighlightId(id);
    const schedule = deps.scheduleClearHighlight ?? ((cb, ms) => void setTimeout(cb, ms));
    schedule(() => {
      if (deps.getHighlightId() === id) deps.setHighlightId(null);
    }, 1200);
  };
}

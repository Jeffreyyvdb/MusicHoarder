import { ApiError, type ChatMessage } from '#lib/api-client.ts';
import { mergeMessages } from '#lib/chat/chat-text.ts';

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
  resizeField: () => void;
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
  async function loadOlder(): Promise<void> {
    const id = deps.getConversationId();
    const first = deps.getMessages()[0]?.id;
    if (first == null || deps.isLoadingOlder()) return;
    deps.setLoadingOlder(true);
    const el = deps.getScroller();
    const fromBottom = el ? el.scrollHeight - el.scrollTop : 0;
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
      if (id === deps.getConversationId()) deps.setLoadingOlder(false);
    }
  }

  async function send(event?: Event): Promise<void> {
    event?.preventDefault();
    const id = deps.getConversationId();
    const body = deps.getText().trim();
    if (!body || deps.isSending()) return;
    deps.setSending(true);
    try {
      const sent = await deps.sendMessage(id, { text: body, replyToId: deps.getReplyTo()?.id });
      deps.refreshConversations();
      if (id !== deps.getConversationId()) return;
      deps.setText('');
      deps.setReplyTo(null);
      await deps.waitTick();
      if (id !== deps.getConversationId()) return;
      deps.resizeField();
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

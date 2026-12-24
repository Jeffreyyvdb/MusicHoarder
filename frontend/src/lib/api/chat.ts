import {
  openReconnectingEventSource,
  requestJson,
  type ReconnectingEventSourceOptions
} from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import { parseEventData } from '#lib/playback-sync/wire.ts';

/** Someone you can chat with. `email` is only sent to administrators. */
export interface ChatPerson {
  id: string;
  name: string;
  email?: string | null;
  isAdmin: boolean;
}

/** A song or album carried by a share link. `token` is null once the link was revoked. */
export interface ChatShare {
  token: string | null;
  scope: 'Song' | 'Album';
  songId: number;
  title: string;
  artist?: string | null;
  album?: string | null;
  year?: number | null;
  hasCover: boolean;
  revoked: boolean;
  /** The viewer owns the song: play it from their own library rather than through the link. */
  ownedByViewer: boolean;
  ownerName?: string | null;
}

export interface ChatLink {
  url: string;
  provider?: 'spotify' | 'youtube' | null;
  kind?: string | null;
  title?: string | null;
  subtitle?: string | null;
  imageUrl?: string | null;
  /** A Spotify track the viewer already has: the song to play instead. */
  librarySongId?: number | null;
}

export type ChatMessageKind = 'text' | 'share' | 'link' | 'shareOpened';

export interface ChatMessage {
  id: number;
  conversationId: string;
  senderId: string;
  mine: boolean;
  kind: ChatMessageKind;
  text?: string | null;
  share?: ChatShare | null;
  link?: ChatLink | null;
  /** A server-written line shown with the message (why a share-link open is in your chats). */
  notice?: string | null;
  createdAtUtc: string;
  /** The message this one answers, as you see it (without its own `replyTo`). */
  replyTo?: ChatMessage | null;
}

export interface ChatConversation {
  id: string;
  /** The other people in it — never you. */
  members: ChatPerson[];
  lastMessage?: ChatMessage | null;
  unreadCount: number;
  lastMessageAtUtc: string;
  lastReadAtUtc?: string | null;
  /** How far the other person has read, in a direct chat: what "Seen" is decided from. */
  peerLastReadAtUtc?: string | null;
}

export interface ChatMessagePage {
  messages: ChatMessage[];
  hasMore: boolean;
}

/** What to send: text, and at most one of a song/album of yours or a link. */
export interface ChatDraft {
  text?: string | null;
  url?: string | null;
  songId?: number | null;
  scope?: 'song' | 'album' | null;
  skin?: string | null;
  /** A message in the same conversation this one answers (sending into one conversation only). */
  replyToId?: number | null;
}

export async function fetchChatConversations(): Promise<ChatConversation[]> {
  return requestJson<ChatConversation[]>('/api/chat/conversations');
}

export async function markChatRead(conversationId: string): Promise<void> {
  await requestJson<unknown>(`/api/chat/conversations/${encodeURIComponent(conversationId)}/read`, {
    method: 'POST'
  });
}

/** The chat stream (server-sent events), through the same-origin proxy. */
export const CHAT_STREAM_URL = `${API_PREFIX}/api/chat/stream`;

export interface ChatStreamHandlers {
  /** The stream (re)opened: anything may have happened while it was down, so re-read. */
  onReady: () => void;
  onMessage: (event: { conversationId: string; messageId: number }) => void;
  onRead: (event: { conversationId: string; userId: string; lastReadAtUtc: string }) => void;
}

/**
 * Open the account's chat stream and keep it open — the same arrangement as
 * {@link openPlaybackStream}: `EventSource` reconnects by itself after the server's routine end of
 * each stream, and an HTTP error (which it never retries) is retried here with the same backoff.
 * Events only say what changed; the handlers re-read. Returns the close function.
 */
export function openChatStream(
  handlers: ChatStreamHandlers,
  options: ReconnectingEventSourceOptions = {}
): () => void {
  const record = (event: Event): Record<string, unknown> | null => {
    const value = parseEventData((event as MessageEvent).data);
    return value && typeof value === 'object' ? (value as Record<string, unknown>) : null;
  };

  return openReconnectingEventSource(
    CHAT_STREAM_URL,
    (es, resetBackoff) => {
      es.addEventListener('ready', () => {
        resetBackoff();
        handlers.onReady();
      });
      es.addEventListener('message', (event) => {
        const body = record(event);
        if (typeof body?.conversationId === 'string' && typeof body.messageId === 'number') {
          handlers.onMessage({ conversationId: body.conversationId, messageId: body.messageId });
        }
      });
      es.addEventListener('read', (event) => {
        const body = record(event);
        if (
          typeof body?.conversationId === 'string' &&
          typeof body.userId === 'string' &&
          typeof body.lastReadAtUtc === 'string'
        ) {
          handlers.onRead({
            conversationId: body.conversationId,
            userId: body.userId,
            lastReadAtUtc: body.lastReadAtUtc
          });
        }
      });
    },
    options
  );
}

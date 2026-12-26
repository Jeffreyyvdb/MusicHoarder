<script lang="ts">
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { barGlass } from '#lib/glass/surfaces.ts';
  import { tick, untrack } from 'svelte';
  import { page } from '$app/state';
  import { ArrowUp, Loader2, MessageCircle, Reply, X } from '@lucide/svelte';
  import { slide } from 'svelte/transition';
  import { toast } from 'svelte-sonner';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';
  import {
    ApiError,
    fetchChatConversation,
    fetchChatMessages,
    sendChatMessage,
    type ChatConversation,
    type ChatMessage
  } from '#lib/api-client.ts';
  import {
    continuesRun,
    conversationTitle,
    dayLabel,
    mergeMessages,
    quoteText,
    seenMessageId,
    startsDay
  } from '#lib/chat/chat-text.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { bottomBar } from '#lib/stores/bottom-bar.svelte.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { incomingChatAnnouncement } from '#lib/announcements.ts';
  import { EASE_OUT, easingOf, prefersReducedMotion } from '#lib/motion.ts';
  import { cn } from '#lib/utils.ts';
  import ChatComposerField from './ChatComposerField.svelte';
  import ChatMessageView from './ChatMessageView.svelte';
  import { createChatThreadActions, createShowMessage } from './chat-thread-actions.ts';

  // One conversation: its messages, oldest at the top, and the composer.
  //
  // On a phone the composer takes the tab bar's slot (the Inbox decision toolbar's arrangement, and
  // Messages' own: a pushed conversation hides the tab bar), and rides up on the keyboard. WebKit has
  // no `interactive-widget`, so the keyboard is measured off the visual viewport while it is open.
  // On md+ it sits in flow under the messages.
  //
  // New messages arrive over the chat stream (the chat store relays its events): the conversation
  // reads what came after its last message and marks it read while it is on screen, which is also
  // what keeps the push notification from firing on your other devices.
  type Props = { conversationId: string; compact: boolean };
  const { conversationId, compact }: Props = $props();

  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const canRequest = $derived(canRequestMusic(user));

  let conversation = $state<ChatConversation | null>(null);
  let messages = $state<ChatMessage[]>([]);
  /** The newest message the server has listed, which one just sent from here may be ahead of. */
  let fetchedUpTo: number | null = null;
  let hasMore = $state(false);
  let loading = $state(true);
  let loadingOlder = $state(false);
  let notFound = $state(false);
  let error = $state<string | null>(null);
  let text = $state('');
  let sending = $state(false);
  let scroller = $state<HTMLElement | null>(null);
  let field = $state<HTMLTextAreaElement | null>(null);
  /** The message the next send answers: picked by swiping it, shown over the composer. */
  let replyTo = $state<ChatMessage | null>(null);
  /** The message a quote just jumped to, lit for a moment. */
  let highlightId = $state<number | null>(null);

  const title = $derived(conversation ? conversationTitle(conversation) : 'Chat');
  const meta = $derived(admin ? (conversation?.members[0]?.email ?? undefined) : undefined);
  const seenId = $derived(seenMessageId(messages, conversation?.peerLastReadAtUtc));

  $effect(() => {
    if (conversation && tabMemory.titleOf(page.url) !== title) tabMemory.setTitle(page.url, title);
  });

  $effect(() => {
    const id = conversationId;
    untrack(() => void openConversation(id));
  });

  async function openConversation(id: string) {
    conversation = null;
    messages = [];
    fetchedUpTo = null;
    hasMore = false;
    loading = true;
    loadingOlder = false;
    sending = false;
    notFound = false;
    error = null;
    replyTo = null;
    highlightId = null;
    try {
      const [conv, firstPage] = await Promise.all([
        fetchChatConversation(id),
        fetchChatMessages(id)
      ]);
      if (id !== conversationId) return;
      conversation = conv;
      messages = firstPage.messages;
      fetchedUpTo = firstPage.messages.at(-1)?.id ?? 0;
      hasMore = firstPage.hasMore;
      chatStore.upsert({ ...conv, unreadCount: 0 });
      // The list renders only once loading is off: scrolling before that scrolls the skeleton.
      loading = false;
      await tick();
      scrollToBottom();
      markRead();
    } catch (e) {
      if (id !== conversationId) return;
      if (e instanceof ApiError && (e.status === 404 || e.status === 403)) notFound = true;
      else {
        error = e instanceof Error ? e.message : 'Could not load this conversation.';
      }
    } finally {
      if (id === conversationId) loading = false;
    }
  }

  function nearBottom(): boolean {
    const el = scroller;
    return !el || el.scrollHeight - el.scrollTop - el.clientHeight < 160;
  }

  function scrollToBottom() {
    if (scroller) scroller.scrollTop = scroller.scrollHeight;
  }

  function markRead() {
    if (typeof document !== 'undefined' && document.visibilityState !== 'visible') return;
    if (!conversation) return;
    void chatStore.markRead(conversationId);
  }

  /** The server's page size for messages after an id. */
  const CATCH_UP_PAGE = 50;

  /** What arrived after the newest message the server has given this thread. */
  async function catchUp() {
    const id = conversationId;
    const last = fetchedUpTo;
    const stick = nearBottom();
    const next = await fetchChatMessages(id, last != null ? { after: last } : {});
    if (id !== conversationId || next.messages.length === 0) return;
    fetchedUpTo = Math.max(fetchedUpTo ?? 0, ...next.messages.map((m) => m.id));
    const existingIds = new Set(messages.map((m) => m.id));
    const incomingPeer = next.messages.filter((m) => !m.mine && !existingIds.has(m.id));
    messages = mergeMessages(messages, next.messages);
    const announcement = incomingChatAnnouncement(title, incomingPeer);
    if (announcement) {
      liveAnnouncer.announce(announcement, {
        politeness: 'polite',
        channel: 'chat',
        throttleMs: 1500
      });
    }
    if (stick) {
      await tick();
      scrollToBottom();
    }
    if (next.messages.some((m) => !m.mine)) markRead();
    if (last != null && next.messages.length >= CATCH_UP_PAGE) return catchUp();
  }

  $effect(() =>
    chatStore.onEvent((event) => {
      if (loading || notFound) return;
      if (
        event.type === 'ready' ||
        (event.type === 'message' && event.conversationId === conversationId)
      ) {
        void catchUp().catch(() => {});
      } else if (
        event.type === 'read' &&
        event.conversationId === conversationId &&
        event.userId !== page.data.user?.id &&
        conversation
      ) {
        conversation = { ...conversation, peerLastReadAtUtc: event.lastReadAtUtc };
      }
    })
  );

  // Back to the app with the conversation open: what came in meanwhile is now read.
  $effect(() => {
    const onVisible = () => {
      if (document.visibilityState === 'visible') markRead();
    };
    document.addEventListener('visibilitychange', onVisible);
    return () => document.removeEventListener('visibilitychange', onVisible);
  });

  const threadActions = createChatThreadActions({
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
    getScroller: () => scroller,
    fetchMessages: fetchChatMessages,
    sendMessage: sendChatMessage,
    refreshConversations: () => {
      void chatStore.refresh();
    },
    scrollToBottom,
    toastError: (message) => {
      toast.error(message);
    },
    waitTick: tick
  });

  function loadOlder() {
    return threadActions.loadOlder();
  }

  function send(event?: Event) {
    return threadActions.send(event);
  }

  function startReply(message: ChatMessage) {
    replyTo = message;
    field?.focus();
  }

  const messageElementId = (id: number) => `chat-message-${id}`;

  /** Scroll to, focus, and announce the message a quote stands for, loading earlier pages until it is there. */
  const showMessage = createShowMessage({
    getConversationId: () => conversationId,
    getMessages: () => messages,
    getHasMore: () => hasMore,
    getTitle: () => title,
    loadOlder,
    waitTick: tick,
    getTargetElement: (id) => document.getElementById(messageElementId(id)),
    prefersReducedMotion,
    getHighlightId: () => highlightId,
    setHighlightId: (next) => {
      highlightId = next;
    },
    toastError: (message) => {
      toast.error(message);
    },
    announce: (message, options) => {
      liveAnnouncer.announce(message, options);
    }
  });

  function onKeydown(event: KeyboardEvent) {
    if (event.key === 'Escape' && replyTo) {
      event.preventDefault();
      replyTo = null;
      return;
    }
    // A hardware keyboard sends with Return (Shift+Return for a new line); a phone's Return key is
    // a new line, and the Send button sends.
    if (isSubmitEnter(event) && !event.shiftKey && !compact) {
      event.preventDefault();
      void send();
    }
  }

  function addToLibrary(url: string) {
    addLinkDialog.open({ initialUrl: url });
  }

  // ── Phone: the composer in the tab bar's slot, above the keyboard ────────────────────────────
  // The composer grows (a reply bar, a few lines of text), so it reports its height: the MiniPlayer
  // docks above it and the list's clearance follows, instead of both assuming the tab bar's 62px.
  let composerHeight = $state(0);
  $effect(() => {
    if (compact && !notFound) return bottomBar.claim('toolbar', () => composerHeight || undefined);
  });

  // As the composer grows or shrinks (on md+ it sits in flow and takes the height from the list), a
  // list read to its end stays at its end, and one scrolled back moves by as much, so what you were
  // reading stays just above the composer. `atEnd` is kept by scrolling, not measured here: by now
  // the clearance has already changed under the list.
  let atEnd = true;
  let composerSeen = 0;
  $effect(() => {
    const grew = composerHeight - composerSeen;
    const first = composerSeen === 0;
    composerSeen = composerHeight;
    if (first || grew === 0) return;
    void tick().then(() => {
      if (!scroller) return;
      if (atEnd) scrollToBottom();
      else scroller.scrollTop += grew;
    });
  });

  /** The reply bar opens out of the composer, and closes faster than it opened. */
  function replyBar(node: Element, { opening }: { opening: boolean }) {
    return slide(node, {
      duration: prefersReducedMotion() ? 0 : opening ? 220 : 160,
      easing: easingOf(EASE_OUT)
    });
  }

  let keyboard = $state(0);
  $effect(() => {
    if (!compact || typeof window === 'undefined' || !window.visualViewport) return;
    const vv = window.visualViewport;
    const update = () => {
      const inset = Math.max(0, window.innerHeight - vv.height - vv.offsetTop);
      const opened = inset > 80 && keyboard <= 80;
      keyboard = inset;
      if (opened && nearBottom()) void tick().then(scrollToBottom);
    };
    update();
    vv.addEventListener('resize', update);
    vv.addEventListener('scroll', update);
    return () => {
      vv.removeEventListener('resize', update);
      vv.removeEventListener('scroll', update);
    };
  });
  const composerBottom = $derived(keyboard > 80 ? `${keyboard + 8}px` : 'var(--mh-tabbar-offset)');
  const compactScrollPad = $derived(
    !compact
      ? '0px'
      : keyboard > 80
        ? `calc(${keyboard + 8}px + ${composerHeight || 62}px + 8px)`
        : `max(var(--mh-content-pad, 0px), calc(var(--mh-tabbar-offset, 8px) + ${composerHeight || 62}px + 8px))`
  );
</script>

{#snippet composer()}
  <form
    bind:offsetHeight={composerHeight}
    class={cn(
      'flex flex-col justify-end',
      compact
        ? 'mh-glass mh-chrome has-[textarea:focus-visible]:ring-ring fixed right-[max(16px,env(safe-area-inset-right))] left-[max(16px,env(safe-area-inset-left))] z-40 min-h-(--mh-tabbar-h) rounded-[31px] p-2 has-[textarea:focus-visible]:ring-2'
        : 'bg-background border-t px-7 py-3'
    )}
    style:bottom={compact ? composerBottom : undefined}
    onsubmit={send}
    {@attach compact ? glassSurface(barGlass) : undefined}
  >
    {#if replyTo}
      {@const author = replyTo.mine ? 'yourself' : title}
      <div in:replyBar={{ opening: true }} out:replyBar={{ opening: false }}>
        <!-- The panel's corners run concentric with the composer's (31px less its 8px padding). -->
        <div
          class={cn(
            'mb-2 flex min-w-0 items-center gap-2.5 py-1.5 pr-1 pl-3',
            compact && 'bg-muted rounded-[23px]'
          )}
        >
          <Reply class="text-primary size-4 shrink-0" aria-hidden="true" />
          <p class="min-w-0 flex-1">
            <span class="text-caption-1 text-foreground block font-semibold md:text-xs">
              Replying to {author}
            </span>
            <span class="text-footnote text-muted-foreground block truncate md:text-xs">
              {quoteText(replyTo)}
            </span>
          </p>
          <button
            type="button"
            aria-label="Cancel reply"
            class="text-muted-foreground focus-visible:ring-ring hover:bg-secondary hover:text-foreground grid size-8 shrink-0 place-items-center rounded-full transition-[background-color,transform] duration-150 focus-visible:ring-2 focus-visible:outline-hidden active:scale-90"
            onpointerdown={(e) => e.preventDefault()}
            onclick={() => {
              replyTo = null;
              field?.focus();
            }}
          >
            <X class="size-4" aria-hidden="true" />
          </button>
        </div>
      </div>
    {/if}
    <div class="flex items-end gap-2">
      <ChatComposerField
        bind:ref={field}
        bind:value={text}
        surface={compact ? 'glass' : 'pill'}
        rows={1}
        placeholder={replyTo ? 'Reply' : 'Message'}
        aria-label={replyTo ? `Reply to ${replyTo.mine ? 'your message' : title}` : 'Message'}
        enterkeyhint={compact ? 'enter' : 'send'}
        onkeydown={onKeydown}
        disabled={!conversation}
      />
      <Button
        type="submit"
        size="icon"
        aria-label="Send"
        class="bg-primary text-primary-foreground focus-visible:ring-ring grid size-11 shrink-0 place-items-center rounded-full transition-[transform,opacity] duration-150 focus-visible:ring-2 focus-visible:outline-hidden not-disabled:active:scale-95 disabled:opacity-40 aria-disabled:opacity-40 md:size-9"
        busy={sending}
        disabled={!text.trim() || !conversation}
        onpointerdown={(e) => e.preventDefault()}
      >
        {#if sending}
          <Loader2 class="size-5 animate-spin" aria-hidden="true" />
        {:else}
          <ArrowUp class="size-5" strokeWidth={2.5} aria-hidden="true" />
        {/if}
      </Button>
    </div>
  </form>
{/snippet}

<div class="flex min-h-0 flex-1 flex-col md:pb-(--mh-content-pad)">
  <div
    bind:this={scroller}
    data-mh-scrollport=""
    data-mh-no-clearance=""
    style:--mh-sticky-bar-pad={compactScrollPad}
    class="min-h-0 flex-1 overflow-y-auto overscroll-contain max-md:pb-(--mh-content-pad)"
    onscroll={(e) => {
      const el = e.currentTarget;
      atEnd = el.scrollHeight - el.scrollTop - el.clientHeight < 24;
    }}
  >
    <PageToolbarV2 {title} {meta} largeTitle={false} headingTag={compact ? 'h1' : 'h2'} />

    {#if loading}
      <div class="flex flex-col gap-3 px-4 py-6 md:px-7" aria-busy="true">
        <Skeleton class="h-9 w-2/3 rounded-[20px]" />
        <Skeleton class="ml-auto h-9 w-1/2 rounded-[20px]" />
        <Skeleton class="h-16 w-3/4 rounded-2xl" />
      </div>
    {:else if notFound}
      <EmptyState
        icon={MessageCircle}
        title="This conversation isn’t here"
        hint="It may belong to another account signed in on this device."
      />
    {:else if error}
      <LoadErrorState
        variant="empty"
        title="Couldn’t load this conversation"
        detail={error}
        retryLabel="Try again"
        onRetry={() => openConversation(conversationId)}
        announceChannel="chat-error"
      />
    {:else}
      {#if hasMore}
        <div class="flex justify-center py-3">
          <Button variant="gray" class="rounded-full" onclick={loadOlder} busy={loadingOlder}>
            {#if loadingOlder}<Loader2 class="animate-spin" aria-hidden="true" />{/if}
            Earlier messages
          </Button>
        </div>
      {/if}

      {#if messages.length === 0}
        <EmptyState
          icon={MessageCircle}
          title={`Say hi to ${title}`}
          hint="Write a message, or pick Send to… on any song or album to share it here."
        />
      {:else}
        <ol class="flex flex-col pt-2 pb-4" aria-label={`Messages with ${title}`}>
          {#each messages as message, i (message.id)}
            {@const previous = messages[i - 1]}
            {@const next = messages[i + 1]}
            {#if startsDay(previous, message)}
              <li
                class="text-caption-1 text-muted-foreground mt-4 mb-1 text-center font-medium md:text-xs"
              >
                {dayLabel(message.createdAtUtc)}
              </li>
            {/if}
            <li
              id={messageElementId(message.id)}
              tabindex="-1"
              class="focus-visible:ring-ring rounded-2xl focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset"
            >
              <ChatMessageView
                {message}
                senderName={title}
                onreply={conversation ? () => startReply(message) : undefined}
                onquote={(id) => void showMessage(id)}
                highlighted={highlightId === message.id}
                continues={continuesRun(previous, message) && !startsDay(previous, message)}
                lastOfRun={!next || !continuesRun(message, next) || startsDay(message, next)}
                onadd={canRequest ? addToLibrary : undefined}
              />
              {#if message.id === seenId}
                <p
                  class="text-caption-2 text-muted-foreground md:text-nav-xs px-5 pt-0.5 text-right md:px-8"
                >
                  Seen
                </p>
              {/if}
            </li>
          {/each}
        </ol>
      {/if}
      {#if compact && keyboard > 80}
        <!-- The keyboard is over the bottom of the list: room to scroll the last message above it. -->
        <div aria-hidden="true" style:height="{keyboard}px"></div>
      {/if}
    {/if}
  </div>

  {#if !notFound}
    {@render composer()}
  {/if}
</div>

<script lang="ts" module>
  import type { PushState as KnownPushState } from '#lib/push/web-push.ts';

  // The last answer, so the notifications row is there from the first frame of a revisit instead of
  // pushing the list down a moment later. An account switch reloads the document.
  let lastPush: KnownPushState | null = null;
</script>

<script lang="ts">
  import { tick } from 'svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { Bell, BellOff, Loader2, MessageCircle, SquarePen, UserRound } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import {
    listAccounts,
    fetchChatPeople,
    sendTestPush,
    startChatConversation,
    type ChatPerson
  } from '#lib/api-client.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import { isDemo } from '#lib/auth/capabilities.ts';
  import { conversationTitle, listTimeLabel, messagePreview } from '#lib/chat/chat-text.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    clearPushAskDismissed,
    disablePush,
    enablePush,
    pushState,
    pushUnblockHint,
    type PushState
  } from '#lib/push/web-push.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { runMutation } from '#lib/ui-feedback.ts';
  import { cn } from '#lib/utils.ts';
  import ChatAvatar from './ChatAvatar.svelte';
  import ChatThread from './ChatThread.svelte';
  import NotificationsRow from './NotificationsRow.svelte';
  import PeoplePicker from './PeoplePicker.svelte';

  // Chats: the conversations with the other people on this MusicHoarder, newest first, and — at
  // /chats/<id> — one of them. A phone shows one at a time (the list is the Chats tab's root, a
  // conversation is pushed on it); md+ shows both side by side, like Messages on a Mac.
  //
  // `?account=` is how a notification says which account it was for: a browser can hold several.
  // When it names a parked account rather than the active one, the page offers to switch.
  type Props = { conversationId?: string | null };
  const { conversationId = null }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const demo = $derived(isDemo(user));

  const conversations = $derived(chatStore.conversations);
  const unread = $derived(chatStore.unreadTotal);
  const headerMeta = $derived(
    !chatStore.loaded || demo ? undefined : unread > 0 ? `${unread} unread` : undefined
  );

  // ── A notification for another account ─────────────────────────────────────────────────────
  const forAccount = $derived(page.url.searchParams.get('account'));
  let otherAccount = $state<{ userId: string; name: string } | null>(null);
  $effect(() => {
    const wanted = forAccount;
    otherAccount = null;
    if (!wanted || !user || wanted === user.id) return;
    // eslint-disable-next-line local/no-silent-fetch-catch -- best-effort lookup for optional account-switch banner
    void listAccounts()
      .then((accounts) => {
        const match = accounts.find((a) => a.userId === wanted && !a.isActive);
        if (match) otherAccount = { userId: match.userId, name: match.displayName || match.email };
      })
      .catch(() => {});
  });

  // ── Notifications (More menu) ──────────────────────────────────────────────────────────────
  const unblockHint = pushUnblockHint(isNativeShell());
  let push = $state<PushState | null>(lastPush);
  $effect(() => {
    lastPush = push;
  });
  let pushWorking = $state(false);
  $effect(() => {
    if (!user || demo) {
      push = null;
      return;
    }
    let cancelled = false;
    void pushState(user.id).then((s) => {
      if (!cancelled) push = s;
    });
    return () => {
      cancelled = true;
    };
  });

  async function turnOnNotifications() {
    if (!user || pushWorking) return;
    const userId = user.id;
    pushWorking = true;
    try {
      // Called directly inside the menu click handler so iOS Safari accepts the user gesture.
      const next = await enablePush(userId);
      push = next;
      if (next === 'on') {
        clearPushAskDismissed(userId);
        toast.success('Notifications are on');
      } else if (next === 'denied') {
        toast.error(`Notifications are blocked. ${unblockHint}`);
      } else if (next === 'unavailable') {
        toast.error('Notifications are turned off.');
      }
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not turn on notifications.');
    } finally {
      pushWorking = false;
    }
  }

  async function turnOffNotifications() {
    if (!user) return;
    const userId = user.id;
    await runMutation(() => disablePush(userId), {
      fallbackError: 'Could not turn off notifications.',
      onSuccess: () => {
        push = 'off';
        toast.success('Notifications are off on this device');
      }
    });
  }

  async function testNotification() {
    try {
      const result = await sendTestPush();
      if (result.delivered === 0)
        toast.error('No device of yours is set up for notifications yet.');
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not send a test notification.');
    }
  }

  // ── New message ────────────────────────────────────────────────────────────────────────────
  let pickerOpen = $state(false);
  const peopleResource = createAsyncResource(() => fetchChatPeople(), {
    fallbackError: 'Could not load people.'
  });

  function newMessage() {
    pickerOpen = true;
    void peopleResource.load();
  }

  async function startWith(person: ChatPerson) {
    try {
      const conversation = await startChatConversation(person.id);
      pickerOpen = false;
      chatStore.upsert(conversation);
      await goto(`/chats/${conversation.id}`);
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not start the conversation.');
    }
  }

  $effect(() => {
    if (!demo) void chatStore.refresh();
  });

  let newMessageButtonRef = $state<HTMLElement | null>(null);
  let chatListBodyRef = $state<HTMLDivElement | null>(null);

  async function handleNotificationsFocusLeave() {
    await tick();
    const target =
      chatListBodyRef?.querySelector<HTMLElement>('ul[aria-label="Conversations"] a[href]') ??
      chatListBodyRef?.querySelector<HTMLElement>('button') ??
      newMessageButtonRef;
    target?.focus();
  }

  const showList = $derived(!compact || conversationId == null);
  const showThread = $derived(conversationId != null);
</script>

{#snippet moreMenu(DropdownMenu: DropdownMenuModule)}
  {#if push === 'on'}
    <DropdownMenu.Item onSelect={testNotification}>
      <Bell /> Send a test notification
    </DropdownMenu.Item>
    <DropdownMenu.Item onSelect={turnOffNotifications}>
      <BellOff /> Turn off notifications here
    </DropdownMenu.Item>
  {:else if push === 'off'}
    <DropdownMenu.Item onSelect={turnOnNotifications} disabled={pushWorking}>
      <Bell /> Turn on notifications here
    </DropdownMenu.Item>
  {/if}
{/snippet}

{#snippet list()}
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2
      title="Chats"
      meta={headerMeta}
      more={!demo && (push === 'on' || push === 'off') ? moreMenu : undefined}
    >
      {#snippet actions()}
        {#if !demo}
          <Button
            bind:ref={newMessageButtonRef}
            variant="ghost"
            size="icon"
            aria-label="New message"
            onclick={newMessage}
          >
            <SquarePen aria-hidden="true" />
          </Button>
        {/if}
      {/snippet}
    </PageToolbarV2>

    <div class="mx-auto flex w-full max-w-3xl flex-col gap-5 pt-2 md:px-4">
      {#if demo}
        <EmptyState
          icon={MessageCircle}
          title="Chat is off for the demo"
          hint="Everyone who tries the demo shares this account, so there is nobody to talk to. On your own MusicHoarder you can send songs to the people you share it with."
        />
      {:else}
        {#if otherAccount}
          {@const target = otherAccount}
          <GroupedList.Section>
            <GroupedList.Row icon={UserRound} label={`That message was for ${target.name}`}>
              {#snippet trailing()}
                <Button
                  variant="gray"
                  class="text-primary h-11 rounded-full md:h-8"
                  busy={accountActions.busy}
                  onclick={() => void accountActions.switchAccountWithFeedback(target.userId)}
                >
                  {#if accountActions.switchingTo === target.userId}
                    <Loader2 class="size-4 animate-spin" aria-hidden="true" />
                    Switching…
                  {:else}
                    Switch
                  {/if}
                </Button>
              {/snippet}
            </GroupedList.Row>
          </GroupedList.Section>
        {/if}

        {#if user}
          <NotificationsRow
            userId={user.id}
            status={push}
            onchange={(s) => (push = s)}
            onFocusLeave={handleNotificationsFocusLeave}
          />
        {/if}

        <div bind:this={chatListBodyRef} class="flex flex-col">
          {#if !chatStore.loaded}
            <SkeletonRegion
              label="Loading conversations…"
              announceChannel="chats-loading"
              contentClass="flex flex-col"
            >
              {#each Array(5) as _, i (i)}
                <div class="flex items-center gap-3 px-4 py-3 md:px-3">
                  <Skeleton class="size-12 shrink-0 rounded-full" />
                  <div class="min-w-0 flex-1 space-y-1.5">
                    <Skeleton class="h-4 w-1/3" />
                    <Skeleton class="h-3 w-2/3" />
                  </div>
                </div>
              {/each}
            </SkeletonRegion>
          {:else if chatStore.failed && conversations.length === 0}
            <LoadErrorState
              variant="empty"
              title="Couldn’t load your chats"
              retryLabel="Try again"
              onRetry={() => chatStore.refresh()}
            />
          {:else if conversations.length === 0}
            <EmptyState
              icon={MessageCircle}
              title="No chats yet"
              hint="Pick Send to… on a song or an album, or start a new message. Songs from Spotify and YouTube can be shared straight into MusicHoarder too."
              action={{ label: 'New message', onclick: newMessage }}
            />
          {:else}
            <ul class="flex flex-col md:gap-0.5" aria-label="Conversations">
              {#each conversations as conversation (conversation.id)}
                {@const selected = conversation.id === conversationId}
                {@const unreadHere = conversation.unreadCount > 0}
                <li>
                  <a
                    href={`/chats/${conversation.id}`}
                    aria-current={selected ? 'page' : undefined}
                    class={cn(
                      'focus-visible:ring-ring flex items-center gap-3 px-4 py-2.5 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:rounded-xl md:px-3',
                      selected ? 'bg-secondary' : 'md:hover:bg-accent'
                    )}
                  >
                    <ChatAvatar person={conversation.members[0]} size={compact ? 52 : 44} />
                    <span class="min-w-0 flex-1 border-b py-1 md:border-b-0">
                      <span class="flex items-baseline gap-2">
                        <span
                          class={cn(
                            'text-body min-w-0 flex-1 truncate md:text-sm',
                            unreadHere ? 'font-semibold' : 'font-medium'
                          )}
                        >
                          {conversationTitle(conversation)}
                        </span>
                        <span
                          class={cn(
                            'text-footnote shrink-0 tabular-nums md:text-xs',
                            unreadHere ? 'text-primary' : 'text-muted-foreground'
                          )}
                        >
                          {conversation.lastMessage
                            ? listTimeLabel(conversation.lastMessageAtUtc)
                            : ''}
                        </span>
                      </span>
                      <span class="flex items-center gap-2">
                        <span
                          class={cn(
                            'text-subheadline md:text-nav min-w-0 flex-1 truncate',
                            unreadHere ? 'text-foreground' : 'text-muted-foreground'
                          )}
                        >
                          {messagePreview(conversation.lastMessage)}
                        </span>
                        {#if unreadHere}
                          <span
                            class="bg-primary text-primary-foreground text-caption-2 grid h-5 min-w-5 shrink-0 place-items-center rounded-full px-1.5 font-semibold tabular-nums"
                          >
                            <span aria-hidden="true">
                              {conversation.unreadCount > 99 ? '99+' : conversation.unreadCount}
                            </span><span class="sr-only">{conversation.unreadCount} unread</span>
                          </span>
                        {/if}
                      </span>
                    </span>
                  </a>
                </li>
              {/each}
            </ul>
          {/if}
        </div>
      {/if}
    </div>
  </ScrollArea>
{/snippet}

<!-- rr-block: never in a session recording (Analytics.svelte). -->
<div class="rr-block flex min-h-0 flex-1">
  {#if showList}
    <div
      class={cn(
        'flex min-h-0 flex-col',
        showThread || !compact ? 'md:w-[360px] md:shrink-0 md:border-r' : 'flex-1',
        compact && 'flex-1'
      )}
    >
      {@render list()}
    </div>
  {/if}
  {#if showThread && conversationId}
    <div class="flex min-h-0 min-w-0 flex-1 flex-col">
      {#key conversationId}
        <ChatThread {conversationId} {compact} />
      {/key}
    </div>
  {:else if !compact}
    <div
      class="text-muted-foreground hidden min-w-0 flex-1 flex-col items-center justify-center gap-2 md:flex"
    >
      <MessageCircle class="size-8" aria-hidden="true" />
      <p class="text-sm">
        {demo ? 'Chat is off for the demo' : 'Pick a conversation, or start a new one.'}
      </p>
    </div>
  {/if}
</div>

<BottomSheet.Root bind:open={pickerOpen} title="New message">
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (pickerOpen = false)}>Cancel</BottomSheet.Action>
  {/snippet}
  <div class="pb-6 md:px-4">
    <PeoplePicker
      people={peopleResource.data ?? []}
      loading={peopleResource.isLoading && !peopleResource.isRetrying}
      error={peopleResource.error}
      retrying={peopleResource.isRetrying}
      onretry={() => void peopleResource.retry()}
      onpick={startWith}
    />
  </div>
</BottomSheet.Root>

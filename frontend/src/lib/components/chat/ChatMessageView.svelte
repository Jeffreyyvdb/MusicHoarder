<script lang="ts">
  import { Reply } from '@lucide/svelte';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import type { ChatMessage } from '#lib/api-client.ts';
  import { linkSegments, quoteText, timeLabel } from '#lib/chat/chat-text.ts';
  import { cn } from '#lib/utils.ts';
  import ChatLinkCard from './ChatLinkCard.svelte';
  import ChatShareCard from './ChatShareCard.svelte';

  // One message. Yours sit on the right in the tint, theirs on the left on the gray fill — the
  // messaging convention both platforms share. A song or link rides under the words as a card. A
  // share-link open is not something anyone wrote: it is centred under the server's line saying why
  // it is in your chats, the way Spotify and TikTok file a link you opened under whoever sent it.
  //
  // Swipe a message right to reply, as in WhatsApp; with a mouse, the reply button beside it shows
  // on hover. A reply carries the message it answers as a quote above it, which jumps back to it.
  type Props = {
    message: ChatMessage;
    /** Display name of the peer for screen-reader sender labels on received messages. */
    senderName?: string;
    /** Same sender as the message above, moments later: no gap. */
    continues?: boolean;
    /** The last of such a run, which carries the time. */
    lastOfRun?: boolean;
    onadd?: (url: string) => void;
    /** Reply to this message. Without it the message offers no reply. */
    onreply?: () => void;
    /** Show the message a reply quotes. */
    onquote?: (id: number) => void;
    /** Briefly lit: the message a quote just jumped to. */
    highlighted?: boolean;
  };
  const {
    message,
    senderName,
    continues = false,
    lastOfRun = true,
    onadd,
    onreply,
    onquote,
    highlighted = false
  }: Props = $props();

  const text = $derived(message.text?.trim() ? message.text : null);
  const segments = $derived(text ? linkSegments(text) : []);
  const senderLabel = $derived(message.mine ? 'You' : senderName?.trim() || 'Sender');
  const quoted = $derived(message.replyTo ?? null);
  const quotedAuthor = $derived(quoted?.mine ? 'You' : senderName?.trim() || 'Them');

  const REPLY_ICON =
    '<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M20 18v-2a4 4 0 0 0-4-4H4"/><path d="m9 17-5-5 5-5"/></svg>';
</script>

{#if message.kind === 'shareOpened'}
  <div class="flex flex-col items-center gap-2 px-4 py-3 md:px-7">
    {#if message.notice}
      <p class="text-footnote text-muted-foreground max-w-sm text-center text-balance md:text-xs">
        {message.notice}
      </p>
    {/if}
    {#if message.share}
      <ChatShareCard share={message.share} />
    {/if}
  </div>
{:else}
  <div
    class={cn(
      'group/message relative flex flex-col px-4 transition-colors duration-500 md:px-7',
      onreply && 'hover:bg-muted',
      message.mine ? 'items-end' : 'items-start',
      continues ? 'mt-0.5' : 'mt-3',
      highlighted && 'bg-primary/10 duration-150'
    )}
    use:swipeRow={{
      side: 'leading',
      tone: 'quiet',
      icon: REPLY_ICON,
      commitAt: 64,
      onswipe: () => onreply?.(),
      disabled: !onreply
    }}
  >
    {#if !continues}
      <span class="sr-only">{senderLabel}: </span>
    {/if}
    {#if quoted}
      <button
        type="button"
        class={cn(
          'focus-visible:ring-ring mb-0.5 flex max-w-[min(80%,34rem)] min-w-0 flex-col rounded-2xl border-l-[3px] px-3 py-1.5 text-left focus-visible:ring-2 focus-visible:outline-hidden',
          message.mine ? 'border-primary bg-primary/15' : 'border-muted-foreground bg-muted'
        )}
        aria-label={`Replying to ${quotedAuthor}: ${quoteText(quoted)}. Show message`}
        onclick={() => onquote?.(quoted.id)}
      >
        <span class="text-caption-1 text-foreground font-semibold md:text-xs">{quotedAuthor}</span>
        <span class="text-footnote text-muted-foreground truncate md:text-xs"
          >{quoteText(quoted)}</span
        >
      </button>
    {/if}
    {#if onreply}
      <!-- The swipe's twin: a mouse cannot swipe, and a screen reader cannot perform a gesture. -->
      <button
        type="button"
        class={cn(
          'text-muted-foreground focus-visible:ring-ring hover:bg-secondary absolute top-1/2 z-10 grid size-8 -translate-y-1/2 place-items-center rounded-full opacity-0 transition-opacity group-hover/message:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden pointer-coarse:sr-only',
          message.mine ? 'left-1 md:left-2' : 'right-1 md:right-2'
        )}
        aria-label={`Reply to ${senderLabel === 'You' ? 'your message' : senderLabel}`}
        onclick={onreply}
      >
        <Reply class="size-4" aria-hidden="true" />
      </button>
    {/if}
    {#if text}
      <p
        class={cn(
          'text-body max-w-[min(80%,34rem)] rounded-[20px] px-3.5 py-2 break-words whitespace-pre-wrap md:text-sm',
          message.mine
            ? 'bg-primary text-primary-foreground forced-colors:border-2 forced-colors:border-solid'
            : 'bg-secondary text-foreground forced-colors:border forced-colors:border-dashed'
        )}
      >
        {#each segments as segment, i (i)}
          {#if segment.kind === 'link'}
            <a
              href={segment.href}
              target="_blank"
              rel="noopener noreferrer"
              class="underline underline-offset-2">{segment.value}</a
            >
          {:else}{segment.value}{/if}
        {/each}
      </p>
    {/if}
    {#if message.share}
      <ChatShareCard share={message.share} class={cn(text && 'mt-1')} />
    {/if}
    {#if message.link}
      <ChatLinkCard link={message.link} {onadd} class={cn(text && 'mt-1')} />
    {/if}
    {#if lastOfRun}
      <time
        datetime={message.createdAtUtc}
        class="text-caption-2 text-muted-foreground mt-1 px-1 tabular-nums md:text-[11px]"
      >
        {timeLabel(message.createdAtUtc)}
      </time>
    {/if}
  </div>
{/if}

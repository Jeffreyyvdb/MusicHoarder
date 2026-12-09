<script lang="ts">
  import { Reply } from '@lucide/svelte';
  import { swipeReply } from '#lib/actions/swipe-reply.ts';
  import type { ChatMessage } from '#lib/api-client.ts';
  import { linkSegments, quoteText, replyCaption, timeLabel } from '#lib/chat/chat-text.ts';
  import { cn } from '#lib/utils.ts';
  import ChatLinkCard from './ChatLinkCard.svelte';
  import ChatShareCard from './ChatShareCard.svelte';

  // One message. Yours sit on the right in the tint, theirs on the left on the gray fill — the
  // messaging convention both platforms share. A song or link rides under the words as a card. A
  // share-link open is not something anyone wrote: it is centred under the server's line saying why
  // it is in your chats, the way Spotify and TikTok file a link you opened under whoever sent it.
  //
  // Swipe a message right to reply, as in WhatsApp; with a mouse, a reply button shows beside the
  // bubble on hover. A reply carries the message it answers above it, as a quieter outlined bubble
  // under a "You replied" line (Instagram's arrangement), which jumps back to it.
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
  const caption = $derived(replyCaption(message));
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
  <!-- An inline-size container: the bubble and cards size off the row (cqw), so the column that
       holds them can shrink to fit and keep the reply button right beside the bubble. -->
  <div
    class={cn(
      'group/message @container relative flex flex-col px-4 md:px-7',
      message.mine ? 'items-end' : 'items-start',
      continues ? 'mt-0.5' : 'mt-3'
    )}
    use:swipeReply={{ onreply: () => onreply?.(), disabled: !onreply }}
  >
    {#if !continues}
      <span class="sr-only">{senderLabel}: </span>
    {/if}
    {#if quoted}
      <button
        type="button"
        class={cn(
          'group/quote focus-visible:ring-ring mb-1 flex min-w-0 flex-col gap-1 rounded-[18px] focus-visible:ring-2 focus-visible:outline-hidden',
          message.mine ? 'items-end text-right' : 'items-start text-left'
        )}
        aria-label={`${caption}: ${quoteText(quoted)}. Show message`}
        onclick={() => onquote?.(quoted.id)}
      >
        <span
          class="text-caption-2 text-muted-foreground flex items-center gap-1 px-1 md:text-[11px]"
        >
          <Reply class="size-3" aria-hidden="true" />{caption}
        </span>
        <span
          class="text-footnote text-muted-foreground border-separator group-hover/quote:bg-muted line-clamp-2 max-w-[min(70cqw,30rem)] rounded-[18px] border px-3 py-1.5 break-words transition-colors duration-150 md:text-xs"
          >{quoteText(quoted)}</span
        >
      </button>
    {/if}
    <div class={cn('flex max-w-full items-center gap-2', message.mine && 'flex-row-reverse')}>
      <div
        data-swipe-anchor
        class={cn(
          'flex min-w-0 flex-col',
          message.mine ? 'items-end' : 'items-start',
          highlighted && (message.mine ? 'mh-chat-flash origin-right' : 'mh-chat-flash origin-left')
        )}
      >
        {#if text}
          <p
            class={cn(
              'text-body max-w-[min(80cqw,34rem)] rounded-[20px] px-3.5 py-2 break-words whitespace-pre-wrap md:text-sm',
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
          <ChatShareCard
            share={message.share}
            class={cn('w-[min(100cqw,24rem)] max-w-full', text && 'mt-1')}
          />
        {/if}
        {#if message.link}
          <ChatLinkCard
            link={message.link}
            {onadd}
            class={cn('w-[min(100cqw,24rem)] max-w-full', text && 'mt-1')}
          />
        {/if}
      </div>
      {#if onreply}
        <!-- The swipe's twin: a mouse cannot swipe, and a screen reader cannot perform a gesture. -->
        <button
          type="button"
          class="text-muted-foreground focus-visible:ring-ring hover:bg-secondary hover:text-foreground grid size-8 shrink-0 scale-90 place-items-center rounded-full opacity-0 transition-[opacity,transform,background-color] duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] group-hover/message:scale-100 group-hover/message:opacity-100 focus-visible:scale-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden active:scale-90 pointer-coarse:sr-only"
          aria-label={`Reply to ${senderLabel === 'You' ? 'your message' : senderLabel}`}
          onclick={onreply}
        >
          <Reply class="size-4" aria-hidden="true" />
        </button>
      {/if}
    </div>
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

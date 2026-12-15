<script lang="ts">
  import ChevronRight from '@lucide/svelte/icons/chevron-right';
  import TriangleAlert from '@lucide/svelte/icons/triangle-alert';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { announceLoadError } from './announce.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    variant?: 'row' | 'banner' | 'empty';
    title: string;
    detail?: string | null;
    onRetry: () => void | Promise<void>;
    retrying?: boolean;
    retryLabel?: string;
    secondaryLink?: { label: string; href: string };
    /** When false in the `row` variant, omits the outer `GroupedList.Section` wrapper. */
    grouped?: boolean;
    /** Route the error announcement through the persistent assertive live region. Defaults to `true`. */
    announce?: boolean;
    /** Optional channel key passed to `liveAnnouncer.announce` to isolate throttling. */
    announceChannel?: string;
    class?: string;
  };

  const {
    variant = 'row',
    title,
    detail = null,
    onRetry,
    retrying = false,
    retryLabel = 'Retry',
    secondaryLink,
    grouped = true,
    announce = true,
    announceChannel,
    class: className
  }: Props = $props();

  $effect(() => {
    announceLoadError({
      announce,
      title,
      detail,
      channel: announceChannel
    });
  });

  let pending = $state(false);
  const busy = $derived(retrying || pending);

  async function handleRetry() {
    if (busy) return;
    pending = true;
    try {
      await onRetry();
    } finally {
      pending = false;
    }
  }
</script>

{#snippet rowContent(rowClass?: string)}
  <GroupedList.Row
    class={rowClass}
    role="alert"
    aria-live={announce ? 'off' : undefined}
    icon={TriangleAlert}
    iconClass="bg-destructive/12 text-destructive-text"
    label={title}
    sublabel={detail ?? undefined}
  >
    {#snippet trailing()}
      <Button
        variant="ghost"
        class="text-primary hover:text-primary h-11 md:h-8"
        onclick={handleRetry}
        {busy}
      >
        {retryLabel}
      </Button>
    {/snippet}
  </GroupedList.Row>
{/snippet}

{#if variant === 'row'}
  {#if grouped}
    <GroupedList.Section class={className}>
      {@render rowContent()}
    </GroupedList.Section>
  {:else}
    {@render rowContent(className)}
  {/if}
{:else if variant === 'banner'}
  <div
    role="alert"
    aria-live={announce ? 'off' : undefined}
    class={cn(
      'bg-card text-card-foreground border-border mx-4 flex items-center justify-between gap-3 rounded-xl border px-4 py-3 md:mx-0',
      className
    )}
  >
    <div class="flex min-w-0 items-center gap-3">
      <span
        aria-hidden="true"
        class="bg-destructive/12 text-destructive-text flex size-8 shrink-0 items-center justify-center rounded-full"
      >
        <TriangleAlert class="size-4" strokeWidth={2} />
      </span>
      <div class="min-w-0">
        <p class="text-body text-foreground font-medium break-words md:text-sm">{title}</p>
        {#if detail}
          <p class="text-subheadline text-muted-foreground break-words md:text-xs">{detail}</p>
        {/if}
      </div>
    </div>
    <Button
      variant="ghost"
      class="text-primary hover:text-primary h-11 shrink-0 md:h-8"
      onclick={handleRetry}
      {busy}
    >
      {retryLabel}
    </Button>
  </div>
{:else}
  <div
    role="alert"
    aria-live={announce ? 'off' : undefined}
    class={cn('flex flex-col items-center gap-2 px-6 py-10 text-center', className)}
  >
    <span
      aria-hidden="true"
      class="bg-destructive/12 text-destructive-text mb-1 flex size-10 items-center justify-center rounded-full"
    >
      <TriangleAlert class="size-5" strokeWidth={2} />
    </span>
    <h2 class="text-headline text-foreground md:text-[0.9375rem]">{title}</h2>
    {#if detail}
      <p class="text-subheadline text-muted-foreground md:text-nav max-w-sm text-balance">
        {detail}
      </p>
    {/if}
    <Button
      variant="gray"
      class="text-primary mt-2 h-11 rounded-full px-5 md:h-8 md:px-3.5"
      onclick={handleRetry}
      {busy}
    >
      {retryLabel}
    </Button>
    {#if secondaryLink}
      <a
        href={secondaryLink.href}
        class="text-primary text-subheadline inline-flex min-h-11 items-center gap-0.5 font-medium hover:underline md:min-h-8 md:text-sm"
      >
        {secondaryLink.label}
        <ChevronRight class="size-3.5" aria-hidden="true" />
      </a>
    {/if}
  </div>
{/if}

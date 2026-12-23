<script lang="ts" module>
  import type { Component } from 'svelte';
  import type { ButtonVariant } from '#lib/components/ui/button/index.js';

  export type EmptyStateIcon = Component<{
    class?: string;
    'aria-hidden'?: boolean | 'true' | 'false';
  }>;

  export type EmptyStateAction = {
    label: string;
    icon?: EmptyStateIcon;
    variant?: ButtonVariant;
    disabled?: boolean;
    title?: string;
    ariaLabel?: string;
  } & ({ onclick: () => void; href?: never } | { href: string; onclick?: never });
</script>

<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { AriaRole } from 'svelte/elements';
  import { Button } from '#lib/components/ui/button/index.js';
  import { cn } from '#lib/utils.js';

  /**
   * The one blank-screen idiom: a muted glyph, a headline that says what happened, a hint that says
   * what to do next, and — when there is something to do — a capsule action (plus optional
   * secondary links or actions). Every list's "nothing here" (a search miss, a filter dead end, an
   * empty library) uses this, so they read and sit alike.
   */
  type Props = {
    icon?: EmptyStateIcon;
    iconClass?: string;
    title: string;
    /** One sentence of next step, as text or a snippet (for inline emphasis). */
    hint?: string | Snippet;
    /** The primary next step as a button or link: "Clear search", "Scan library", "Open Chats". */
    action?: EmptyStateAction;
    /** Optional secondary capsule links or actions rendered below the primary action. */
    secondaryActions?: EmptyStateAction[];
    /** Override the ARIA role; pass `null` to omit `role` when a persistent live region announces the state. */
    role?: AriaRole | null;
    class?: string;
  };
  const {
    icon: Icon,
    iconClass,
    title,
    hint,
    action,
    secondaryActions,
    role,
    class: className
  }: Props = $props();
  const resolvedRole = $derived(role === undefined ? 'status' : (role ?? undefined));
</script>

<div
  role={resolvedRole}
  class={cn('flex flex-col items-center gap-2 px-8 py-16 text-center', className)}
>
  {#if Icon}
    <Icon class={cn('text-muted-foreground mb-1 size-7', iconClass)} aria-hidden="true" />
  {/if}
  <p class="text-headline text-foreground md:text-[0.9375rem]">{title}</p>
  {#if hint}
    <p class="text-subheadline text-muted-foreground md:text-nav max-w-sm text-balance">
      {#if typeof hint === 'string'}{hint}{:else}{@render hint()}{/if}
    </p>
  {/if}
  {#if action}
    {@const actionVariant = action.variant ?? 'gray'}
    {@const ActionIcon = action.icon}
    <Button
      variant={actionVariant}
      href={action.href}
      onclick={action.onclick}
      disabled={action.disabled}
      title={action.title}
      aria-label={action.ariaLabel}
      class={cn(
        'mt-3 h-11 rounded-full px-5 md:h-9 md:px-5',
        actionVariant === 'gray' && 'text-primary md:h-8 md:px-3.5'
      )}
    >
      {#if ActionIcon}
        <ActionIcon class="size-4" aria-hidden="true" />
      {/if}
      {action.label}
    </Button>
  {/if}
  {#if secondaryActions && secondaryActions.length > 0}
    <div class="mt-2 flex flex-wrap items-center justify-center gap-2">
      {#each secondaryActions as item (item.label)}
        {@const ItemIcon = item.icon}
        <Button
          variant={item.variant ?? 'gray'}
          href={item.href}
          onclick={item.onclick}
          disabled={item.disabled}
          title={item.title}
          aria-label={item.ariaLabel}
          class="h-10 rounded-full px-4 md:h-8 md:px-3.5"
        >
          {#if ItemIcon}
            <ItemIcon class="text-muted-foreground size-4" aria-hidden="true" />
          {/if}
          {item.label}
        </Button>
      {/each}
    </div>
  {/if}
</div>

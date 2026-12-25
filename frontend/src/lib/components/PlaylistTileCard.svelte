<script lang="ts">
  import { ListMusic, Plus, Check, Loader2 } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { chromeGlass } from '#lib/glass/surfaces.ts';

  // Shared playlist cover tile for Discover and Spotify grids: square artwork (8px radius, no
  // card border) with the title and subtitle under it. The tile is a link to the playlist detail
  // page; the corner badge or action button is a sibling of the link so interactive controls are
  // never nested.
  type Props = {
    title: string;
    subtitle: string;
    coverUrl?: string | null;
    href: string;
    /** Called as the link is followed (the grid remembers its scroll position). */
    onOpen?: () => void;
    /** When true, renders the completed check badge instead of the corner action button. */
    completed?: boolean;
    /** Accessible label for the completed check badge. */
    completedLabel?: string;
    /** When provided (and not completed), renders the corner action button. */
    onAction?: () => void;
    /** Accessible label for the corner action button. */
    actionAriaLabel?: string;
    /** Tooltip title for the corner action button. */
    actionTitle?: string;
    /** Shows a spinner on the corner action while a request is in flight. */
    isBusy?: boolean;
    /** Heading element level for the playlist title. Defaults to `'h2'`. */
    headingTag?: 'h2' | 'h3' | 'h4';
  };

  const {
    title,
    subtitle,
    coverUrl = null,
    href,
    onOpen,
    completed = false,
    completedLabel = 'Completed',
    onAction,
    actionAriaLabel,
    actionTitle,
    isBusy = false,
    headingTag = 'h2'
  }: Props = $props();
</script>

<div class="relative min-w-0">
  <a {href} onclick={() => onOpen?.()} class="group/tile focus-ring block rounded-md">
    <div
      class="bg-muted relative aspect-square w-full overflow-hidden rounded-md shadow-[0_1px_2px_rgb(0_0_0/0.08)] transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] group-active/tile:scale-[0.97]"
    >
      {#if coverUrl}
        <img
          src={coverUrl}
          alt=""
          loading="lazy"
          draggable="false"
          class="size-full object-cover"
          crossorigin="anonymous"
        />
      {:else}
        <div class="flex size-full items-center justify-center">
          <ListMusic class="text-muted-foreground size-10" aria-hidden="true" />
        </div>
      {/if}
    </div>
    <div class="mt-1.5 min-w-0">
      <svelte:element this={headingTag} class="text-subheadline truncate font-medium md:text-sm">
        {title}
      </svelte:element>
      <p class="text-footnote text-muted-foreground truncate md:text-xs">{subtitle}</p>
    </div>
  </a>

  <!-- Over the artwork, so it takes the dark translucent disc media controls use on covers; 32px
       to look at, a 44pt hit area on touch. -->
  {#if completed}
    <span
      role="img"
      aria-label={completedLabel}
      class="bg-primary text-primary-foreground pointer-events-none absolute top-1.5 right-1.5 grid size-7 place-items-center rounded-full shadow-sm"
    >
      <Check class="size-4" strokeWidth={2.75} aria-hidden="true" />
    </span>
  {:else if onAction}
    <Button
      variant="ghost"
      size="icon"
      aria-label={actionAriaLabel}
      title={actionTitle}
      busy={isBusy}
      onclick={() => onAction?.()}
      class="focus-ring absolute top-1.5 right-1.5 grid size-8 place-items-center rounded-full bg-black/50 text-white shadow-sm backdrop-blur-md transition-[background-color,transform] duration-150 after:absolute after:-inset-1.5 hover:bg-black/65 hover:text-white active:scale-[0.94] aria-disabled:opacity-60"
      {@attach glassSurface(chromeGlass)}
    >
      {#if isBusy}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {:else}
        <Plus class="size-[18px]" strokeWidth={2.5} aria-hidden="true" />
      {/if}
    </Button>
  {/if}
</div>

<script lang="ts">
  import { Pin } from '@lucide/svelte';
  import LibraryArtV2 from '#lib/components/v2/LibraryArtV2.svelte';
  import {
    entryHref,
    entrySubtitle,
    entryTitle,
    type LibraryEntry,
    type LibraryView
  } from '#lib/library-feed.ts';
  import { cn } from '#lib/utils.ts';

  // One Your Library entry, as a list row (art, title, "Album · Artist") or a grid card. `dense`
  // is the desktop sidebar's tighter row. A pinned entry carries Spotify's green pin before its
  // subtitle; Local Files adds an amber "N review" capsule while scanned files wait on tags.
  type Props = {
    entry: LibraryEntry;
    view?: LibraryView;
    dense?: boolean;
    /** Highlight the row whose page is open (the sidebar). */
    current?: boolean;
  };
  const { entry, view = 'list', dense = false, current = false }: Props = $props();

  const title = $derived(entryTitle(entry));
  const subtitle = $derived(entrySubtitle(entry));
  const pinned = $derived(entry.type === 'pinned');
  const review = $derived(entry.type === 'pinned' ? entry.pinned.reviewCount : 0);
  const round = $derived(entry.type === 'item' && entry.item.kind === 'artist');
  const label = $derived(
    [title, subtitle, pinned ? 'pinned' : null, review ? `${review} need review` : null]
      .filter(Boolean)
      .join(', ')
  );
</script>

{#snippet meta(compactText: boolean)}
  <span
    class={cn(
      'text-muted-foreground flex min-w-0 items-center gap-1',
      compactText ? 'text-[12px]' : 'text-subheadline md:text-[12.5px]'
    )}
  >
    {#if pinned}
      <Pin
        class="size-3 shrink-0 rotate-45 text-[#2fbd55]"
        fill="currentColor"
        strokeWidth={2}
        aria-hidden="true"
      />
    {/if}
    <span class="truncate">{subtitle}</span>
    {#if review > 0}
      <span
        data-mh-review-badge=""
        class="ml-1 shrink-0 rounded-full bg-amber-400/15 px-1.5 py-px text-[11px] font-semibold text-amber-400 tabular-nums"
        >{review} review</span
      >
    {/if}
  </span>
{/snippet}

{#if view === 'grid'}
  <a
    href={entryHref(entry)}
    aria-label={label}
    data-mh-library-entry=""
    class="group focus-visible:ring-ring flex min-w-0 flex-col gap-2 rounded-lg p-1 transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]"
  >
    <LibraryArtV2
      {entry}
      size={176}
      class={cn(
        'aspect-square !h-auto !w-full shadow-[0_4px_14px_rgba(0,0,0,0.45)]',
        round && '!rounded-full'
      )}
    />
    <span class={cn('flex min-w-0 flex-col px-0.5', round && 'items-center text-center')}>
      <span class="text-subheadline truncate font-semibold md:text-[13px] md:font-medium"
        >{title}</span
      >
      {@render meta(true)}
    </span>
  </a>
{:else}
  <a
    href={entryHref(entry)}
    aria-label={label}
    aria-current={current ? 'page' : undefined}
    data-mh-library-entry=""
    class={cn(
      'focus-visible:ring-ring active:bg-accent md:hover:bg-accent flex min-w-0 items-center gap-3 rounded-lg transition-colors duration-100 focus-visible:ring-2 focus-visible:outline-hidden',
      dense ? 'min-h-12 px-2 py-1' : 'min-h-16 px-4 py-1.5 md:px-2',
      current && 'bg-accent'
    )}
  >
    <LibraryArtV2 {entry} size={dense ? 40 : 52} />
    <span class="flex min-w-0 flex-1 flex-col gap-0.5">
      <span
        class={cn(
          'truncate',
          dense ? 'text-[13px] font-medium' : 'text-body md:text-[14px] md:font-medium',
          current && 'text-primary'
        )}>{title}</span
      >
      {@render meta(dense)}
    </span>
  </a>
{/if}

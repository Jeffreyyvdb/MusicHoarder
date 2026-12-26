<script lang="ts">
  import type { Snippet } from 'svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { cn } from '#lib/utils.ts';

  // One row of an Inbox queue list (Tag review, Duplicates, AI flagged).
  //
  // Phone: a Mail-style plain row — 44pt art, a 17pt title over a 15pt status line, an inset
  // hairline from the text to the edge — that pushes the detail (it is a real link). Desktop: the
  // dense row of the 320px list pane, with the selected row held by a tint rule on its leading
  // edge, as before. The same element serves both: the link's click is turned into a URL replace
  // on desktop by the queue's selection (QueueSelection.onRowClick).
  type Props = {
    href: string;
    onclick: (event: MouseEvent) => void;
    /** The desktop pane's current row. */
    selected: boolean;
    compact: boolean;
    /**
     * The row's art: the track's cover when there is one (`url`), else the initials tile drawn
     * from artist and title — so a song looks here as it does in Tracks.
     */
    cover: { artist: string; title: string; url?: string | null };
    title: string;
    /** A title derived from the file name reads as one (monospace). */
    titleMono?: boolean;
    /** Decided rows (Tag review's skipped ones) drop to secondary text — never an opacity. */
    muted?: boolean;
    /** Passed to `Cover` so virtualized rows don't stall cover loads on scroll in WebKit. */
    eager?: boolean;
    /** Fills a fixed-height virtual slot without overflowing or extra vertical margins. */
    virtual?: boolean;
    /** Hides the compact inset hairline on the last row of a flattened virtual group. */
    lastInGroup?: boolean;
    /** The second line: status glyph + word, then context. */
    detail: Snippet;
    trailing?: Snippet;
  };

  const {
    href,
    onclick,
    selected,
    compact,
    cover,
    title,
    titleMono = false,
    muted = false,
    eager = false,
    virtual = false,
    lastInGroup = false,
    detail,
    trailing
  }: Props = $props();
</script>

<a
  {href}
  {onclick}
  aria-current={selected && !compact ? 'true' : undefined}
  class={cn(
    'group/row focus-ring-inset relative flex w-full items-center gap-3 pl-4 text-left',
    'active:bg-accent transition-colors duration-100',
    virtual ? 'h-full min-h-0 overflow-hidden' : 'min-h-[60px] md:mb-0.5 md:min-h-0',
    'md:hover:bg-accent md:gap-2.5 md:rounded-md md:border-l-2 md:border-transparent md:py-2 md:pr-2.5 md:pl-2',
    selected && 'md:border-l-primary md:bg-sidebar-accent md:hover:bg-sidebar-accent'
  )}
>
  <Cover
    artist={cover.artist}
    title={cover.title}
    coverUrl={cover.url ?? null}
    size={compact ? 44 : 40}
    corner={6}
    dprCap={3}
    {eager}
  />
  <!-- The hairline belongs to the text column, so it starts where the text does (UITableView's
       inset separator) and is dropped under the last row of a group. -->
  <div
    class={cn(
      'after:bg-separator relative flex min-w-0 flex-1 items-center gap-2 self-stretch py-2 pr-4 after:absolute after:inset-x-0 after:bottom-0 after:h-(--hairline) group-last/row:after:hidden md:py-0 md:pr-0 md:after:hidden',
      lastInGroup && 'after:hidden'
    )}
  >
    <div class="min-w-0 flex-1">
      <div
        class={cn(
          'text-body md:text-nav truncate md:leading-5 md:font-medium',
          titleMono && 'font-mono md:text-xs',
          muted && 'text-muted-foreground'
        )}
      >
        {title}
      </div>
      <div
        class="text-subheadline text-muted-foreground flex min-w-0 items-center gap-1.5 md:text-[0.71875rem] md:leading-4"
      >
        {@render detail()}
      </div>
    </div>
    {@render trailing?.()}
  </div>
</a>

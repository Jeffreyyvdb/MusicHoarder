<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { HTMLAttributes } from 'svelte/elements';
  import { cn, type WithElementRef } from '#lib/utils.js';

  type Props = WithElementRef<Omit<HTMLAttributes<HTMLDivElement>, 'children'>> & {
    /** Section header — a short sentence-case label, or a snippet for anything richer. */
    header?: string | Snippet;
    /** Explanatory footnote under the section. */
    footer?: string | Snippet;
    /** Stable id for the footer element so inputs can link it with `aria-describedby`. */
    footerId?: string;
    /** Live-region role for the footer (`'alert'` styles the text as destructive). */
    footerRole?: 'alert' | 'status';
    /** The rows (GroupedList.Row) or any cell content. */
    children: Snippet;
    /** Classes for the rounded cell container (the section's outer box takes `class`). */
    contentClass?: string;
    /**
     * Make the header a real heading (<h2>/<h3>) on a long grouped page — a hub, Pipeline,
     * History, Settings — so VoiceOver's rotor can jump between sections. It looks exactly the
     * same (preflight resets a heading's size and weight). Leave it off in sheets and on short
     * lists, and wherever the headers are navigation rather than page structure.
     */
    headingLevel?: 2 | 3;
    /** Optional tabindex for the section header (for example `-1` as a programmatic focus anchor). */
    headerTabIndex?: number;
  };

  let {
    ref = $bindable(null),
    header,
    footer,
    footerId,
    footerRole,
    children,
    class: className,
    contentClass,
    headingLevel,
    headerTabIndex,
    ...restProps
  }: Props = $props();

  const headerId = $props.id();
</script>

<!--
	iOS inset-grouped section: a footnote header, the cells in one rounded --card container, a
	footnote footer. 16px side margins on compact and inside a BottomSheet at every width (at md+ a
	page's own column supplies the margin); the header and footer text line up with the row
	labels. On a sheet or dialog `[data-elevated]` moves --card up a step, so the same section
	reads on #F2F2F7 / #1C1C1E sheets with no prop.
-->
<div
  bind:this={ref}
  data-slot="grouped-list-section"
  class={cn('mx-4 md:mx-0 md:in-data-[slot=bottom-sheet-content]:mx-4', className)}
  {...restProps}
>
  {#if header}
    <svelte:element
      this={headingLevel ? `h${headingLevel}` : 'div'}
      id={headerId}
      tabindex={headerTabIndex}
      class="text-footnote text-muted-foreground px-4 pb-1.5"
    >
      {#if typeof header === 'string'}{header}{:else}{@render header()}{/if}
    </svelte:element>
  {/if}
  <div
    role="group"
    aria-labelledby={header ? headerId : undefined}
    data-slot="grouped-list-content"
    class={cn(
      'bg-card text-card-foreground overflow-hidden rounded-xl',
      // A wrapper around rows has the card's corners too, for the rows' focus rings to follow.
      '[&>:has(>[data-slot=grouped-list-row])]:first:rounded-t-[inherit] [&>:has(>[data-slot=grouped-list-row])]:last:rounded-b-[inherit]',
      contentClass
    )}
  >
    {@render children()}
  </div>
  {#if footer}
    <div
      id={footerId}
      role={footerRole}
      class={cn(
        'text-footnote px-4 pt-1.5',
        footerRole === 'alert' ? 'text-destructive-text' : 'text-muted-foreground'
      )}
    >
      {#if typeof footer === 'string'}{footer}{:else}{@render footer()}{/if}
    </div>
  {/if}
</div>

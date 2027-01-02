<script lang="ts">
  import type { Component, Snippet } from 'svelte';
  import type { HTMLAnchorAttributes, HTMLButtonAttributes } from 'svelte/elements';
  import ChevronRightIcon from '@lucide/svelte/icons/chevron-right';
  import { disclosureProps } from '#lib/disclosure.ts';
  import { cn, type WithElementRef } from '#lib/utils.js';

  type Props = WithElementRef<
    Omit<HTMLButtonAttributes, 'children' | 'value'> & Omit<HTMLAnchorAttributes, 'children'>
  > & {
    /** The row's title. Omit it only when `children` supplies the whole main column. */
    label?: string;
    /** A second line under the label (the row grows to 56px+). */
    sublabel?: string;
    /** Trailing secondary value, e.g. "545 GB" or "On". */
    value?: string | number;
    /** A 29px neutral icon tile before the label (glyph in --foreground on --muted). */
    icon?: Component<{ class?: string; strokeWidth?: number }>;
    /** Overrides the icon tile's look — colour is for status only. */
    iconClass?: string;
    /** Custom leading content instead of an icon tile (album art, an avatar). */
    leading?: Snippet;
    /** Custom trailing content (a Switch, a spinner, a button) — after the value. */
    trailing?: Snippet;
    /** Extra main-column content under the label (a progress bar, a status line). */
    children?: Snippet;
    /** Show a disclosure chevron: this row navigates somewhere. */
    chevron?: boolean;
    /** Red label — a destructive action (put it last, in its own section). */
    destructive?: boolean;
    disabled?: boolean;
    /**
     * In-flight async action state: keeps the button focusable with `aria-disabled="true"` and
     * `aria-busy="true"` instead of native `disabled`, so the browser does not drop focus to
     * `document.body` while the request runs.
     */
    busy?: boolean;
    /** The current item of a list used as navigation (the md+ Settings pane list). */
    selected?: boolean;
    /**
     * Disclosure trigger state: emits `aria-expanded` and conditional `aria-controls` via
     * `disclosureProps` so collapsed rows never reference an unmounted panel `id`.
     */
    disclosure?: { open: boolean; controls: string };
  };

  let {
    ref = $bindable(null),
    href,
    onclick,
    label,
    sublabel,
    value,
    icon: Icon,
    iconClass,
    leading,
    trailing,
    children,
    chevron = false,
    destructive = false,
    disabled = false,
    busy = false,
    selected = false,
    disclosure,
    class: className,
    ...restProps
  }: Props = $props();

  function suppressClick(event: MouseEvent) {
    event.preventDefault();
    event.stopPropagation();
  }

  // <a> when it navigates, <button> when it acts, a plain <div> when it only shows something (a
  // switch row: the Switch in `trailing` is the control, not the row).
  const tag = $derived(href && !disabled ? 'a' : onclick ? 'button' : 'div');
  const interactive = $derived(tag !== 'div' && !disabled && !busy);
</script>

<!--
	One iOS list cell: min 44pt (56+ with a sublabel), body text on compact and the desktop 14px at
	md+, value trailing in secondary text, a 16px chevron in the tertiary tier. A grid with fixed
	columns (leading · content · trailing · chevron; absent ones collapse to 0) so the hairline
	separator — the ::after, placed as a grid item from the main column to the far edge — starts at
	the label whatever the leading content is, like UITableView's; it is dropped after the last row.
	The content keeps label words intact before truncating the secondary value. When they cannot
	share a line, the value wraps below; long words (an email, a path) still wrap within the row.
	The focus ring is the full-strength tint: it is the row's only focus indicator (no border), and a
	50% ring measured 2.2–2.7:1 against the cell, under the 3:1 non-text minimum.
	The first and last rows take the corners of the section's rounded container: that container clips
	them, and a square ring would lose its corners to it. The section hands them on through a
	wrapper around the rows (a radio group, a disclosure panel).
-->
<svelte:element
  this={tag}
  bind:this={ref}
  data-slot="grouped-list-row"
  data-selected={selected || undefined}
  href={tag === 'a' && !busy ? href : undefined}
  role={tag === 'a' && busy ? 'link' : undefined}
  tabindex={tag === 'a' && busy ? 0 : undefined}
  type={tag === 'button' ? 'button' : undefined}
  disabled={tag === 'button' ? (busy ? undefined : disabled) : undefined}
  aria-disabled={busy || disabled ? 'true' : undefined}
  aria-busy={busy ? 'true' : undefined}
  aria-current={selected && tag === 'a' ? 'page' : undefined}
  onclick={disabled ? undefined : busy ? suppressClick : onclick}
  class={cn(
    'group/grouped-row relative grid w-full grid-cols-[auto_minmax(0,1fr)_auto_auto] items-center px-4 py-2 text-left focus-visible:outline-hidden',
    'first:rounded-t-[inherit] last:rounded-b-[inherit]',
    sublabel ? 'min-h-14' : 'min-h-11',
    'after:bg-separator after:col-start-2 after:col-end-5 after:row-start-1 after:-mr-4 after:-mb-2 after:h-(--hairline) after:self-end last:after:hidden',
    'has-[:is(input,textarea)[aria-invalid="true"]]:ring-ring-destructive has-[:is(input,textarea)[aria-invalid="true"]]:ring-1 has-[:is(input,textarea)[aria-invalid="true"]]:ring-inset',
    'has-[:is(input,textarea):focus-visible]:ring-ring has-[:is(input,textarea):focus-visible]:ring-2 has-[:is(input,textarea):focus-visible]:ring-inset',
    'has-[:is(input,textarea)[aria-invalid="true"]:focus-visible]:ring-ring has-[:is(input,textarea)[aria-invalid="true"]:focus-visible]:ring-2',
    tag !== 'div' &&
      !disabled &&
      'focus-visible:ring-ring focus-visible:ring-2 focus-visible:ring-inset',
    interactive && 'active:bg-accent hover:bg-accent cursor-pointer transition-colors duration-100',
    selected && 'bg-sidebar-accent hover:bg-sidebar-accent',
    (disabled || busy) && 'cursor-not-allowed',
    busy && 'opacity-50',
    className
  )}
  {...disclosure ? disclosureProps(disclosure.open, disclosure.controls) : {}}
  {...restProps}
>
  {#if leading}
    <span class="col-start-1 row-start-1 mr-3 flex items-center">{@render leading()}</span>
  {:else if Icon}
    <span
      aria-hidden="true"
      class={cn(
        'bg-muted text-foreground col-start-1 row-start-1 mr-3 flex size-[29px] items-center justify-center rounded-[7px]',
        iconClass
      )}
    >
      <Icon class="size-[18px]" strokeWidth={2} />
    </span>
  {/if}
  <span class="col-start-2 row-start-1 flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1">
    <span class="flex max-w-full min-w-0 flex-[1_0_min-content] flex-col justify-center">
      {#if label}
        <span
          class={cn(
            'text-body break-words md:text-sm',
            destructive
              ? 'text-destructive-text'
              : disabled
                ? 'text-muted-foreground-dim'
                : 'text-foreground'
          )}
        >
          {label}
        </span>
      {/if}
      {#if sublabel}
        <span class="text-subheadline text-muted-foreground break-words md:text-xs">
          {sublabel}
        </span>
      {/if}
      {@render children?.()}
    </span>
    {#if value != null && value !== ''}
      <span
        class="text-body text-muted-foreground ml-auto max-w-[min(50%,16rem)] min-w-0 flex-auto truncate text-right tabular-nums md:text-sm"
      >
        {value}
      </span>
    {/if}
  </span>
  {#if trailing}
    <span class="col-start-3 row-start-1 ml-3 flex items-center">{@render trailing()}</span>
  {/if}
  {#if chevron}
    <ChevronRightIcon
      aria-hidden="true"
      class="text-muted-foreground-dim col-start-4 row-start-1 -mr-1 ml-2 size-4"
      strokeWidth={2.5}
    />
  {/if}
</svelte:element>

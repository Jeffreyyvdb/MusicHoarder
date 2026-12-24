<script lang="ts" module>
  export type SegmentedControlItem<T extends string = string> = {
    value: T;
    label: string;
    /** Shown after the label in a lighter weight, e.g. "Playlists 12". */
    count?: number | string;
    /** Optional explicit ID for the tab button when role="tablist". */
    id?: string;
    /** Optional ID of the controlled tabpanel when role="tablist". */
    controls?: string;
    disabled?: boolean;
  };
</script>

<script lang="ts" generics="T extends string">
  import { untrack } from 'svelte';
  import { cn } from '#lib/utils.js';
  import { glassControlsOn, glassSegments } from '#lib/glass/glass-controls.svelte.ts';
  import { findTablistWiringWarning, segmentedPanelId, segmentedTabId } from './ids.ts';

  type Props = {
    items: SegmentedControlItem<T>[];
    value?: T;
    /** Accessible name of the control. */
    label: string;
    /** Use "radiogroup" for value pickers and "tablist" for panel switchers. */
    role?: 'radiogroup' | 'tablist';
    /**
     * Prefix for deterministic tab and tabpanel IDs when role="tablist". Pair with
     * `tabpanelProps(idPrefix, activeValue)` on the controlled panel container.
     */
    idPrefix?: string;
    onValueChange?: (value: T) => void;
    class?: string;
  };

  let {
    items,
    value = $bindable(),
    label,
    role = 'tablist',
    idPrefix,
    onValueChange,
    class: className
  }: Props = $props();

  const fallbackId = $props.id();
  const prefix = $derived(idPrefix ?? fallbackId);

  // iOS's rule for a segmented control: two to five short, equal-weight choices. More than that
  // (Settings' seven sections, say) wants a list or a tab strip — say so loudly while developing.
  // Also warn when a tablist omits idPrefix and per-item controls, since screen readers need a
  // linked role="tabpanel".
  if (import.meta.env.DEV && typeof window === 'undefined') {
    untrack(() => {
      const warning = findTablistWiringWarning(label, role, items, idPrefix);
      if (warning) console.error(warning);
    });
  }

  $effect(() => {
    if (!import.meta.env.DEV) return;
    if (items.length > 5) {
      console.error(
        `SegmentedControl "${label}": ${items.length} segments — use at most 5 (a list or SectionTabsV2 for more).`
      );
    }
    const warning = findTablistWiringWarning(label, role, items, idPrefix);
    if (warning) console.error(warning);
  });

  const selectedIndex = $derived(items.findIndex((item) => item.value === value));

  let buttons: HTMLButtonElement[] = $state([]);

  function select(index: number, focus = false): void {
    const item = items[index];
    if (!item || item.disabled) return;
    if (focus) buttons[index]?.focus();
    if (item.value === value) return;
    value = item.value;
    onValueChange?.(item.value);
  }

  // Arrow keys move the selection (and focus) like a native tablist, wrapping at the ends;
  // Home/End jump to the ends. Disabled segments are skipped. Only the selected segment is in
  // the Tab order.
  function onkeydown(event: KeyboardEvent): void {
    const n = items.length;
    const enabled = (i: number) => !items[i]?.disabled;
    const steps: Record<string, number> = {
      ArrowRight: 1,
      ArrowDown: 1,
      ArrowLeft: -1,
      ArrowUp: -1
    };
    const step = steps[event.key] ?? 0;
    let target = -1;
    if (step !== 0) {
      const from = Math.max(0, selectedIndex);
      for (let i = 1; i <= n && target < 0; i++) {
        const candidate = (((from + step * i) % n) + n) % n;
        if (enabled(candidate)) target = candidate;
      }
    } else if (event.key === 'Home') {
      for (let i = 0; i < n && target < 0; i++) if (enabled(i)) target = i;
    } else if (event.key === 'End') {
      for (let i = n - 1; i >= 0 && target < 0; i--) if (enabled(i)) target = i;
    }
    if (target < 0) return;
    event.preventDefault();
    select(target, true);
  }
</script>

{#if items.length > 1}
  <!--
		One thumb that slides under the labels (transform only), equal-width segments, 32px visual.
		Each segment's hit area grows to 44pt vertically on touch without growing the control.
	-->
  <div
    {role}
    aria-label={label}
    data-slot="segmented-control"
    class={cn(
      'bg-muted relative grid min-h-8 w-full auto-cols-fr grid-flow-col rounded-[9px] p-0.5 select-none forced-colors:border',
      className
    )}
    {@attach glassSegments(() => ({ value: value ?? null }))}
  >
    {#if selectedIndex >= 0}
      <span
        aria-hidden="true"
        data-slot="segmented-control-thumb"
        class="bg-segmented-thumb border-segmented-thumb-border pointer-events-none absolute inset-y-0.5 left-0.5 rounded-[7px] border shadow-[0_1px_2px_rgb(0_0_0/0.12),0_0_0_0.5px_rgb(0_0_0/0.04)] transition-transform duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] forced-colors:border-2 forced-colors:border-[CanvasText]"
        style:width="calc((100% - 4px) / {items.length})"
        style:transform="translateX({selectedIndex * 100}%)"
      ></span>
    {/if}
    {#each items as item, i (item.value)}
      {@const selected = i === selectedIndex}
      <button
        bind:this={buttons[i]}
        type="button"
        id={role === 'tablist' ? (item.id ?? segmentedTabId(prefix, item.value)) : item.id}
        role={role === 'radiogroup' ? 'radio' : 'tab'}
        aria-checked={role === 'radiogroup' ? selected : undefined}
        aria-selected={role === 'tablist' ? selected : undefined}
        aria-controls={role === 'tablist'
          ? (item.controls ??
            (idPrefix && selected ? segmentedPanelId(prefix, item.value) : undefined))
          : undefined}
        tabindex={selected || (selectedIndex < 0 && i === 0) ? 0 : -1}
        disabled={item.disabled}
        data-state={selected ? 'active' : 'inactive'}
        class={cn(
          'focus-visible:ring-ring text-subheadline md:text-nav relative z-10 flex min-h-7 min-w-0 items-center justify-center gap-1 rounded-[7px] px-2 font-semibold transition-colors after:absolute after:inset-x-0 after:inset-y-0 focus-visible:ring-2 focus-visible:outline-hidden disabled:cursor-not-allowed disabled:opacity-50 md:leading-4 md:font-medium pointer-coarse:after:-inset-y-2',
          selected ? 'text-foreground' : 'text-muted-foreground hover:text-foreground'
        )}
        onclick={() => select(i)}
        {onkeydown}
      >
        <span class="truncate">{item.label}</span>
        {#if item.count != null}
          <!-- Muted on the track; inherits on the thumb, where muted would fall to 2.3:1 on
					     the dark #636366 thumb. -->
          <span class={cn('font-normal tabular-nums', !selected && 'text-muted-foreground')}>
            {item.count}
          </span>
        {/if}{#if selected && glassControlsOn()}
          <!-- The Glass theme's lens settles into this, in the thumb's colour and corners. (Last,
               and with no space before it, so the markup is as it was while the theme is off.) -->
          <span
            aria-hidden="true"
            data-glass-highlight=""
            class="bg-segmented-thumb absolute inset-0 -z-10 rounded-[7px] shadow-[0_1px_2px_rgb(0_0_0/0.12),0_0_0_0.5px_rgb(0_0_0/0.04)] [[data-glass-moving]_&]:opacity-0"
          ></span>
        {/if}
      </button>
    {/each}
  </div>
{/if}

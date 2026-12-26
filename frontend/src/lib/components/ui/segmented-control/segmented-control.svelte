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
  import { glassControlsOn, glassSegments } from '#lib/glass/glass-controls.svelte.ts';
  import {
    findTablistWiringWarning,
    resolveSegmentedKeyTarget,
    segmentedPanelId,
    segmentedTabId
  } from './ids.ts';

  type BaseProps = {
    items: readonly SegmentedControlItem<T>[];
    value?: T;
    /** Use "radiogroup" for value pickers and "tablist" for panel switchers. */
    role?: 'radiogroup' | 'tablist';
    /**
     * Prefix for deterministic tab and tabpanel IDs when role="tablist". Pair with
     * `tabpanelProps(idPrefix, activeValue)` on the controlled panel container.
     */
    idPrefix?: string;
    /** Disables the entire control and all segment buttons. */
    disabled?: boolean;
    onValueChange?: (value: T) => void;
    class?: string;
  };

  type Props = BaseProps &
    (
      | {
          /** Accessible name of the control. */
          label: string;
          /** ID of an element labelling the control (applied as aria-labelledby instead of aria-label). */
          labelledBy?: string;
        }
      | {
          /** Accessible name of the control. */
          label?: string;
          /** ID of an element labelling the control (applied as aria-labelledby instead of aria-label). */
          labelledBy: string;
        }
    );

  let {
    items,
    value = $bindable(),
    label,
    labelledBy,
    role = 'tablist',
    idPrefix,
    disabled = false,
    onValueChange,
    class: className
  }: Props = $props();

  const fallbackId = $props.id();
  const prefix = $derived(idPrefix ?? fallbackId);
  const accessibleName = $derived(label ?? labelledBy ?? '');

  // iOS's rule for a segmented control: two to five short, equal-weight choices. More than that
  // (Settings' seven sections, say) wants a list or a tab strip — say so loudly while developing.
  // Also warn when a tablist omits idPrefix and per-item controls, since screen readers need a
  // linked role="tabpanel".
  if (import.meta.env.DEV && typeof window === 'undefined') {
    untrack(() => {
      const warning = findTablistWiringWarning(accessibleName, role, items, idPrefix);
      if (warning) console.error(warning);
    });
  }

  $effect(() => {
    if (!import.meta.env.DEV) return;
    if (items.length > 5) {
      console.error(
        `SegmentedControl "${accessibleName}": ${items.length} segments — use at most 5 (a list or SectionTabsV2 for more).`
      );
    }
    const warning = findTablistWiringWarning(accessibleName, role, items, idPrefix);
    if (warning) console.error(warning);
  });

  const selectedIndex = $derived(items.findIndex((item) => item.value === value));

  let buttons: HTMLButtonElement[] = $state([]);

  function select(index: number, focus = false): void {
    if (disabled) return;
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
    if (disabled) return;
    const target = resolveSegmentedKeyTarget(event.key, selectedIndex, items, disabled);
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
    aria-label={labelledBy ? undefined : label}
    aria-labelledby={labelledBy}
    aria-disabled={disabled ? 'true' : undefined}
    data-slot="segmented-control"
    class={[
      // Without cn(): it would bring tailwind-merge to the sign-in page. `:where` lets a caller's own
      // width win instead.
      'bg-muted relative grid min-h-8 auto-cols-fr grid-flow-col rounded-[9px] p-0.5 select-none forced-colors:border [:where(&)]:w-full',
      className
    ]}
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
        disabled={disabled || item.disabled}
        data-state={selected ? 'active' : 'inactive'}
        class={[
          'focus-ring text-subheadline md:text-nav relative z-10 flex min-h-7 min-w-0 items-center justify-center gap-1 rounded-[7px] px-2 font-semibold transition-colors after:absolute after:inset-x-0 after:inset-y-0 focus-visible:z-20 disabled:cursor-not-allowed disabled:opacity-50 md:leading-4 md:font-medium pointer-coarse:after:-inset-y-2',
          selected ? 'text-foreground' : 'text-muted-foreground enabled:hover:text-foreground'
        ]}
        onclick={() => select(i)}
        {onkeydown}
      >
        <span class="truncate">{item.label}</span>
        {#if item.count != null}
          <!-- Muted on the track; inherits on the thumb, where muted would fall to 2.3:1 on
					     the dark #636366 thumb. -->
          <span class={['font-normal tabular-nums', !selected && 'text-muted-foreground']}>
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

<script lang="ts">
  import type { Snippet } from 'svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import {
    joinDescribedBy,
    normalizeFieldErrors,
    type FieldRowContext
  } from '#lib/components/settings/field-wiring.ts';
  import { cn } from '#lib/utils.ts';

  /**
   * A form cell inside a GroupedList section: a caption over a full-width control, then an
   * optional inline error and hint. Stacked rather than label-left/field-right because a phone is
   * too narrow for a path or a secret beside its label. Ends in the same inset hairline as a
   * GroupedList row (none after the last cell), so fields and rows share one section.
   */
  type Props = {
    /** The caption; rendered as a <label> when `for` names the control. */
    label: string;
    for?: string;
    /** Explanation under the control. */
    hint?: string | Snippet;
    /** Inline validation or save error(s) rendered in a single alert region. */
    error?: string | string[] | null;
    /** Editable control snippet receiving ARIA wiring helpers. */
    control?: Snippet<[FieldRowContext]>;
    /** Plain content for read-only rows that do not need ARIA wiring. */
    children?: Snippet;
    class?: string;
  };

  const { label, for: forId, hint, error, control, children, class: className }: Props = $props();

  const generatedId = $props.id();
  const baseId = $derived(forId || generatedId);
  const hintId = $derived(`${baseId}-hint`);
  const errorId = $derived(`${baseId}-error`);
  const errorList = $derived(normalizeFieldErrors(error));
  const hasError = $derived(errorList.length > 0);
  const invalid = $derived<true | undefined>(hasError ? true : undefined);
  const describedBy = $derived(joinDescribedBy(hasError && errorId, Boolean(hint) && hintId));
</script>

<div
  data-slot="grouped-list-row"
  class={cn(
    'relative flex flex-col gap-1.5 px-4 py-3',
    'after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden',
    className
  )}
>
  {#if forId}
    <label for={forId} class="text-subheadline text-muted-foreground md:text-xs">{label}</label>
  {:else}
    <span class="text-subheadline text-muted-foreground md:text-xs">{label}</span>
  {/if}
  {#if control}
    {@render control({ describedBy, invalid, hintId, errorId })}
  {:else if children}
    {@render children()}
  {/if}
  {#if hasError}
    {#if errorList.length === 1}
      <StatusLine id={errorId} tone="error">{errorList[0]}</StatusLine>
    {:else}
      <div id={errorId} role="alert" class="flex flex-col gap-1">
        {#each errorList as message, i (`${i}:${message}`)}
          <StatusLine tone="error" role={null}>{message}</StatusLine>
        {/each}
      </div>
    {/if}
  {/if}
  {#if hint}
    <p id={hintId} class="text-footnote text-muted-foreground md:text-xs">
      {#if typeof hint === 'string'}{hint}{:else}{@render hint()}{/if}
    </p>
  {/if}
</div>

<!--
  The glass body of a bare Input or Textarea. An <input> cannot hold the library's canvas, so under
  the Glass theme the control is wrapped in a block that takes the room the control took (its
  placement classes move to the wrapper, field.svelte.ts) and the wrapper is the glass; the control
  inside goes clear once the glass has drawn. With the theme off this renders the control as it was,
  with no wrapper.

  `control` renders the native element and is handed the classes it should wear.
-->
<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { ClassValue } from 'svelte/elements';
  import type { Attachment } from 'svelte/attachments';
  import { cn } from '#lib/utils.js';
  import { glassActive } from './glass-mode.svelte.ts';
  import { glassField, splitFieldClass } from './field.svelte.ts';

  let { class: className, control }: { class?: ClassValue | null; control: Snippet<[string]> } =
    $props();

  const split = $derived(splitFieldClass(cn(className)));

  /** The wrapper is as round as its control (a class on the control, which may change at a breakpoint). */
  const followRadius: Attachment<HTMLElement> = (host) => {
    const field = host.querySelector('input,textarea');
    if (!field) return;
    const copy = () => (host.style.borderRadius = getComputedStyle(field).borderRadius);
    copy();
    const watch = new ResizeObserver(copy);
    watch.observe(field);
    return () => watch.disconnect();
  };
</script>

{#if glassActive()}
  <div
    data-slot="glass-field"
    class={cn('relative block w-full min-w-0', split.host)}
    {@attach glassField()}
    {@attach followRadius}
  >
    {@render control(split.control)}
  </div>
{:else}
  {@render control(cn(className))}
{/if}

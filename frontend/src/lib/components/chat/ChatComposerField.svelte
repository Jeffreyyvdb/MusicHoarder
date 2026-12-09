<script lang="ts">
  import type { HTMLTextareaAttributes } from 'svelte/elements';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
  import { cn, type WithElementRef, type WithoutChildren } from '#lib/utils.js';

  type Surface = 'pill' | 'grouped' | 'glass';

  type Props = WithoutChildren<WithElementRef<HTMLTextareaAttributes, HTMLTextAreaElement>> & {
    /**
     * Visual container surface:
     * - `'pill'`: standalone filled composer (owns its full-strength 2px `--ring` focus ring).
     * - `'glass'`: transparent field inside the compact glass `<form>` (delegates focus ring to the form).
     * - `'grouped'`: transparent field inside a `GroupedList.Row` (delegates focus ring to the row).
     */
    surface?: Surface;
  };

  let {
    ref = $bindable(null),
    value = $bindable(''),
    surface = 'pill',
    maxlength = 4000,
    autocapitalize = 'sentences',
    oninput,
    class: className,
    ...restProps
  }: Props = $props();

  // The field grows with its text up to 160px through CSS `field-sizing: content`. This sizes it by
  // hand only where that is unsupported (before Safari 26.2, Firefox 152 and Chrome 123).
  const fieldSizesItself = typeof CSS !== 'undefined' && CSS.supports('field-sizing', 'content');

  function resize() {
    const el = ref;
    if (!el || fieldSizesItself) return;
    el.style.height = 'auto';
    el.style.height = `${Math.min(el.scrollHeight, 160)}px`;
  }

  $effect(() => {
    void value;
    resize();
  });

  function handleInput(event: Event & { currentTarget: EventTarget & HTMLTextAreaElement }): void {
    resize();
    oninput?.(event);
  }
</script>

<Textarea
  bind:ref
  bind:value
  data-slot="chat-composer-field"
  data-surface={surface}
  {maxlength}
  {autocapitalize}
  class={cn(
    'resize-none border-0 text-[16px] focus-visible:border-transparent md:text-sm',
    surface === 'pill' &&
      'bg-secondary focus-visible:ring-ring max-h-40 min-h-11 min-w-0 flex-1 rounded-[18px] px-3 py-2.5 leading-6 focus-visible:ring-2 md:min-h-9 md:px-3 md:py-1.5',
    surface === 'glass' &&
      'max-h-40 min-h-11 min-w-0 flex-1 rounded-none bg-transparent px-3 py-2.5 leading-6 focus-visible:ring-0 focus-visible:ring-transparent md:min-h-9 md:px-3 md:py-1.5',
    surface === 'grouped' &&
      'min-h-0 w-full min-w-0 rounded-none bg-transparent px-0 py-1 focus-visible:ring-0 focus-visible:ring-transparent md:px-0 md:py-1',
    className
  )}
  oninput={handleInput}
  {...restProps}
/>

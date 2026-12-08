<script lang="ts">
  import { Check, Copy } from '@lucide/svelte';

  type Props = {
    /** The exact text copied to the clipboard (and rendered, unless `children` overrides). */
    text: string;
    /** Window-chrome label, e.g. "your-server : ~" or "docker-compose.yml". */
    label?: string;
    class?: string;
  };
  const { text, label = 'your-server : ~', class: className = '' }: Props = $props();

  let copied = $state(false);
  let copyFailed = $state(false);
  let timer: ReturnType<typeof setTimeout> | undefined;

  $effect(() => () => clearTimeout(timer));

  function copy() {
    // Clipboard is browser-only; the button is inert during SSR until hydrated.
    if (!navigator.clipboard?.writeText) {
      fail();
      return;
    }
    navigator.clipboard.writeText(text).then(flash).catch(fail);
  }
  function flash() {
    copyFailed = false;
    copied = true;
    clearTimeout(timer);
    timer = setTimeout(() => (copied = false), 1800);
  }
  function fail() {
    copied = false;
    copyFailed = true;
    clearTimeout(timer);
    timer = setTimeout(() => (copyFailed = false), 1800);
  }
</script>

<!-- min-w-0: in a grid or flex parent the <pre>'s max-content would otherwise size this block
     (and the column around it) to the longest command line; the <pre> scrolls sideways instead. -->
<div
  class="bg-surface-sunken border-border min-w-0 overflow-hidden rounded-[10px] border {className}"
  style="box-shadow: 0 8px 24px rgba(0,0,0,0.08), 0 0 0 0.5px rgba(0,0,0,0.06);"
>
  <div class="bg-card border-border flex items-center gap-2 border-b px-3 py-2.5">
    <span class="flex gap-1.5" aria-hidden="true">
      <span class="block size-[9px] rounded-full" style="background:#ff5f57"></span>
      <span class="block size-[9px] rounded-full" style="background:#febc2e"></span>
      <span class="block size-[9px] rounded-full" style="background:#28c840"></span>
    </span>
    <span class="text-muted-foreground ml-1 font-mono text-[11px]">{label}</span>
    <button
      type="button"
      onclick={copy}
      class="text-primary hover:bg-accent focus-visible:ring-ring relative ml-auto inline-flex items-center gap-1.5 rounded-md px-2 py-1 text-[12px] font-medium transition-colors after:absolute after:-inset-x-1 after:-inset-y-2.5 focus-visible:ring-2 focus-visible:outline-hidden"
    >
      {#if copied}
        <Check class="size-3" aria-hidden="true" /> Copied
      {:else if copyFailed}
        <Copy class="size-3" aria-hidden="true" /> Failed
      {:else}
        <Copy class="size-3" aria-hidden="true" /> Copy
      {/if}
    </button>
  </div>
  <!-- svelte-ignore a11y_no_noninteractive_tabindex (Keyboard users need to scroll overflowing commands.) -->
  <pre
    data-scroll-x
    tabindex="0"
    role="region"
    aria-label={`${label} command`}
    class="text-muted-foreground focus-visible:ring-ring overflow-x-auto overflow-y-hidden px-4 py-3.5 font-mono text-[12.5px] leading-[1.7] focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset">{text}</pre>
  <span class="sr-only" role="status" aria-live="polite" aria-atomic="true">
    {copied ? `Copied ${label} to clipboard` : copyFailed ? `Failed to copy ${label}` : ''}
  </span>
</div>

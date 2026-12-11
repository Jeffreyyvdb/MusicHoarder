<script lang="ts">
  import { AlertCircle, Loader2 } from '@lucide/svelte';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import { parseLrc } from '#lib/lyrics/parse-lrc.ts';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { chromeGlass } from '#lib/glass/surfaces.ts';

  const {
    doc,
    currentTimeMs,
    secondarySynced,
    secondaryPlain,
    loading = false,
    error = false,
    onRetry
  }: {
    doc: LyricsDoc;
    currentTimeMs: number | null;
    secondarySynced?: string;
    secondaryPlain?: string;
    loading?: boolean;
    error?: boolean;
    onRetry?: () => void;
  } = $props();

  const isLoading = $derived(loading || doc.loadState === 'loading');
  const isError = $derived(!isLoading && (error || doc.loadState === 'error'));
  const lines = $derived(parseLrc(doc.synced ?? ''));
  const secondary = $derived(parseLrc(secondarySynced ?? ''));
  const active = $derived.by(() => {
    if (currentTimeMs === null) return -1;
    let index = -1;
    for (let i = 0; i < lines.length; i++) {
      if (lines[i].timeMs > currentTimeMs) break;
      index = i;
    }
    return index;
  });
  const secondaryText = $derived(
    active < 0
      ? ''
      : secondary.length === lines.length
        ? secondary[active]?.text
        : secondary.find((line) => line.timeMs === lines[active]?.timeMs)?.text
  );
  const plainText = $derived(doc.plain || doc.synced || '');

  function handleRetry() {
    if (onRetry) {
      onRetry();
    } else {
      doc.retry();
    }
  }
</script>

{#if isLoading}
  <div
    class="flex items-center justify-center gap-2 text-sm text-white/90 [text-shadow:0_2px_8px_#000] sm:text-base"
    role="status"
  >
    <Loader2 class="size-4 shrink-0 animate-spin" aria-hidden="true" />
    <span>Loading lyrics…</span>
  </div>
{:else if isError}
  <div
    class="flex flex-col items-center justify-center gap-2 text-center text-sm text-white/90 [text-shadow:0_2px_8px_#000] sm:text-base"
    role="alert"
  >
    <p class="flex items-center justify-center gap-1.5">
      <AlertCircle class="size-4 shrink-0 text-white/90" aria-hidden="true" />
      <span>Couldn’t load lyrics.</span>
    </p>
    <button
      type="button"
      class="pointer-events-auto inline-flex h-9 items-center justify-center rounded-full border border-white/60 bg-white/15 px-4 text-sm font-medium text-white transition-colors hover:bg-white/25 focus-visible:ring-2 focus-visible:ring-white/80 focus-visible:outline-hidden pointer-coarse:h-11"
      data-drag-ignore
      onclick={handleRetry}
      {@attach glassSurface(chromeGlass)}
    >
      Retry
    </button>
  </div>
{:else if lines.length > 0}
  {#if active >= 0 && lines[active].text}
    <p
      class="text-center text-xl leading-snug font-semibold text-balance whitespace-pre-line [text-shadow:0_2px_8px_#000] sm:text-3xl"
    >
      {lines[active].text}
    </p>
    {#if secondaryText}
      <p
        class="mt-2 text-center text-base text-balance text-white/90 [text-shadow:0_2px_8px_#000] sm:text-xl"
      >
        {secondaryText}
      </p>
    {/if}
  {/if}
{:else if plainText}
  <!-- svelte-ignore a11y_no_noninteractive_tabindex (Keyboard users need to scroll plain lyrics.) -->
  <div
    class="pointer-events-auto min-h-0 overflow-y-auto overscroll-contain text-center text-lg whitespace-pre-line [text-shadow:0_2px_8px_#000]"
    tabindex="0"
    role="region"
    aria-label="Lyrics"
    data-video-lyrics-scroll
    data-drag-ignore
  >
    {plainText}
    {#if secondaryPlain}<p class="mt-3 text-white/90">{secondaryPlain}</p>{/if}
  </div>
{:else}
  <p class="text-center text-sm text-white/90 [text-shadow:0_2px_8px_#000] sm:text-base">
    No lyrics available for this song.
  </p>
{/if}

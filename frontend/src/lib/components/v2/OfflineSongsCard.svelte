<script lang="ts">
  import { ArrowDownToLine } from '@lucide/svelte';
  import { formatSongCount } from '#lib/download-status.ts';
  import { cn } from '#lib/utils.ts';

  let { count, shelf = false }: { count: number; shelf?: boolean } = $props();
</script>

<a
  href="/tracks?f=downloaded&offline=1"
  class={cn(
    'focus-visible:ring-ring flex flex-col gap-2 rounded-lg p-1 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97]',
    shelf && 'w-[138px] shrink-0 snap-start p-0.5 md:w-[164px]'
  )}
>
  <span class="bg-primary/15 text-primary grid aspect-square w-full place-items-center rounded-lg">
    <ArrowDownToLine class="size-12" aria-hidden="true" />
  </span>
  <span class="min-w-0 px-0.5">
    <span class="text-subheadline md:text-nav block truncate font-semibold">Offline Songs</span>
    <span class="text-footnote text-muted-foreground block truncate md:text-xs"
      >{formatSongCount(count)}</span
    >
  </span>
</a>

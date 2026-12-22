<script lang="ts">
  import { Skeleton } from '#lib/components/ui/skeleton/index.ts';

  type Props = {
    compact: boolean;
    ariaHidden?: boolean;
  };

  const { compact, ariaHidden = false }: Props = $props();
</script>

{#if compact}
  <ul aria-hidden={ariaHidden ? 'true' : undefined}>
    {#each Array(10) as _, i (i)}
      <li class="flex min-h-14 items-center gap-3 px-4">
        <Skeleton class="size-11 shrink-0 rounded-full" />
        <div class="flex-1 space-y-1.5">
          <Skeleton class="h-3.5 w-1/2" />
          <Skeleton class="h-3 w-1/3" />
        </div>
      </li>
    {/each}
  </ul>
{:else}
  <div
    aria-hidden={ariaHidden ? 'true' : undefined}
    class="grid grid-cols-4 gap-x-4 gap-y-6 md:grid-cols-5 lg:grid-cols-6 xl:grid-cols-7"
  >
    {#each Array(14) as _, i (i)}
      <div class="flex flex-col items-center gap-2 p-1">
        <Skeleton class="aspect-square w-full rounded-full" />
        <div class="w-full space-y-1.5 px-0.5">
          <Skeleton class="mx-auto h-3 w-3/4" />
          <Skeleton class="mx-auto h-3 w-1/2" />
        </div>
      </div>
    {/each}
  </div>
{/if}

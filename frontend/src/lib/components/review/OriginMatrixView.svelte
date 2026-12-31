<script lang="ts">
  import { Check } from '@lucide/svelte';
  import type { OriginMatrix } from '#lib/review-helpers.ts';
  import { cn } from '#lib/utils.ts';
  import * as Table from '#lib/components/ui/table/index.js';

  type Props = { matrix: OriginMatrix };
  const { matrix }: Props = $props();
</script>

{#if matrix.columns.length <= 1}
  <div class="text-muted-foreground py-8 text-center text-sm">
    No provider proposed any values for this file.
  </div>
{:else}
  <Table.Root
    containerClass="border-border rounded-lg border"
    class="w-full border-collapse text-left"
  >
    <Table.Caption visuallyHidden>Provider origin matrix</Table.Caption>
    <Table.Header>
      <Table.Row class="bg-muted">
        <Table.Head
          class="border-border text-muted-foreground border-r border-b px-3 py-2.5 align-bottom text-xs font-medium"
        >
          Field / Provider
        </Table.Head>
        {#each matrix.columns as col (col.key)}
          <Table.Head class="border-border min-w-[140px] border-b px-3 py-2.5">
            <div class="flex items-center gap-1.5">
              <span
                class="size-2 rounded-full"
                style="background: {col.color}"
                aria-hidden="true"
              ></span>
              <span class="text-xs font-semibold">{col.label}</span>
            </div>
          </Table.Head>
        {/each}
      </Table.Row>
    </Table.Header>
    <Table.Body>
      {#each matrix.rows as row (row.field)}
        <Table.Row class="border-border border-b last:border-b-0">
          <Table.Head
            scope="row"
            class="border-border bg-muted border-r px-3 py-2.5 align-middle font-medium"
          >
            <span class="text-nav">{row.label}</span>
            {#if row.missing}
              <span class="text-muted-foreground text-nav-xs ml-1.5">missing</span>
            {/if}
          </Table.Head>
          {#each row.cells as cell, ci (matrix.columns[ci].key)}
            <Table.Cell class="px-2 py-1.5 align-middle whitespace-normal">
              {#if cell.value == null}
                <span class="text-muted-foreground-dim block text-center">
                  <span aria-hidden="true">·</span>
                  <span class="sr-only">No value</span>
                </span>
              {:else}
                <div
                  class={cn(
                    'text-nav relative rounded-md px-2.5 py-2 break-words',
                    cell.winning && 'border-primary bg-primary/10 border forced-colors:border-2'
                  )}
                >
                  {#if cell.winning || cell.pct != null}
                    <div class="mb-0.5 flex items-center justify-between gap-1.5">
                      {#if cell.winning}
                        <span
                          class="text-primary text-nav-xs inline-flex items-center gap-1 font-semibold"
                        >
                          <Check class="size-3 shrink-0" aria-hidden="true" />
                          <span aria-hidden="true">Selected</span>
                          <span class="sr-only">Selected value</span>
                        </span>
                      {:else}
                        <span></span>
                      {/if}
                      {#if cell.pct != null}
                        <span class="text-primary text-nav-xs tabular-nums">{cell.pct}%</span>
                      {/if}
                    </div>
                  {/if}
                  <span class={cn(cell.value.length > 18 && 'text-nav-xs font-mono')}>
                    {cell.value}
                  </span>
                </div>
              {/if}
            </Table.Cell>
          {/each}
        </Table.Row>
      {/each}
    </Table.Body>
  </Table.Root>
{/if}

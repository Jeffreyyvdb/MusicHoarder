<script lang="ts">
  import { untrack } from 'svelte';
  import { toast } from 'svelte-sonner';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import {
    createExportDataController,
    type ExportDataSnapshot,
    type ExportStatus,
    type ReadyExport
  } from '#lib/components/settings/export-data.ts';
  import { exportMyData } from '#lib/data-export.ts';

  /** A copy of this account's data. The demo has none: its account is everyone's. */
  type Props = {
    demo: boolean;
    /** Optional initial state for SSR tests. */
    initialState?: Partial<ExportDataSnapshot>;
  };
  const { demo, initialState }: Props = $props();

  let busy = $state(untrack(() => initialState?.busy ?? false));
  let ready = $state.raw<ReadyExport | null>(untrack(() => initialState?.ready ?? null));
  let status = $state<ExportStatus | null>(untrack(() => initialState?.status ?? null));

  const controller = createExportDataController(
    {
      exportMyData,
      notifySuccess: (message) => toast.success(message),
      notifyError: (message) => toast.error(message),
      onChange: (snapshot) => {
        busy = snapshot.busy;
        ready = snapshot.ready;
        status = snapshot.status;
      }
    },
    untrack(() => initialState)
  );
</script>

{#snippet footer()}
  <div class="flex flex-col gap-2">
    {#if status}
      <StatusLine tone={status.tone}>{status.message}</StatusLine>
    {/if}
    <p>
      {#if demo}
        Everyone who tries MusicHoarder shares this demo account, so its data can’t be exported.
      {:else}
        One file with your account, song list, likes, play counts, listening history, playlists,
        share links, the messages you sent and more. It holds no music files, passwords or keys.
      {/if}
    </p>
  </div>
{/snippet}

<GroupedList.Section headingLevel={2} header="Your data" {footer}>
  {#if demo}
    <GroupedList.Row label="Not available in the demo" disabled />
  {:else if ready}
    <ActionRow label="Save the file…" {busy} onclick={() => void controller.saveReady()} />
    <GroupedList.Row onclick={() => controller.discardReady()} {busy}>
      <span class="text-body text-muted-foreground md:text-sm">Discard prepared file</span>
    </GroupedList.Row>
  {:else}
    <ActionRow
      label={busy ? 'Preparing your data…' : 'Export your data'}
      {busy}
      onclick={() => void controller.start()}
    />
  {/if}
</GroupedList.Section>

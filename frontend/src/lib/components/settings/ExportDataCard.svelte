<script lang="ts">
  import { toast } from 'svelte-sonner';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import { exportMyData, type DataExport } from '#lib/data-export.ts';

  /** A copy of this account's data. The demo has none: its account is everyone's. */
  type Props = { demo: boolean };
  const { demo }: Props = $props();

  let busy = $state(false);
  let ready = $state.raw<Extract<DataExport, { kind: 'ready' }> | null>(null);

  async function run(action: () => Promise<void>) {
    if (busy) return;
    busy = true;
    try {
      await action();
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not export your data.');
    } finally {
      busy = false;
    }
  }

  const start = () =>
    run(async () => {
      const result = await exportMyData();
      if (result.kind === 'ready') ready = result;
    });
</script>

<GroupedList.Section
  headingLevel={2}
  header="Your data"
  footer={demo
    ? 'Everyone who tries MusicHoarder shares this demo account, so its data can’t be exported.'
    : 'One file with your account, song list, likes, play counts, listening history, playlists, share links, the messages you sent and more. It holds no music files, passwords or keys.'}
>
  {#if demo}
    <GroupedList.Row label="Not available in the demo" disabled />
  {:else if ready}
    {@const file = ready}
    <ActionRow label="Save the file…" {busy} onclick={() => void run(file.share)} />
  {:else}
    <ActionRow label="Export your data" {busy} onclick={() => void start()} />
  {/if}
</GroupedList.Section>

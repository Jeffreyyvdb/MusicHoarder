<script lang="ts">
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  // What is kept on this phone, and the way to take it all off. Only in the iPhone app.
  const library = $derived(downloadsStore.library);
  const states = $derived([...library.songs.values()].map((song) => song.state));
  const ready = $derived(states.filter((state) => state === 'ready').length);
  const waiting = $derived(states.filter((state) => state === 'waiting').length);
  const failed = $derived(states.filter((state) => state === 'failed').length);

  const songs = (count: number) => (count === 1 ? '1 song' : `${count.toLocaleString()} songs`);
  const detail = $derived(
    [
      waiting > 0 &&
        `${songs(waiting)} ${library.waitsForWifi ? 'waiting for Wi-Fi' : 'on the way'}`,
      failed > 0 && `${songs(failed)} could not be downloaded`
    ]
      .filter(Boolean)
      .join(' · ')
  );

  let removeOpen = $state(false);

  async function removeAll() {
    try {
      await downloadsStore.removeAll();
    } catch {
      toast.error('Couldn’t remove your downloads');
    }
  }
</script>

{#if downloadsStore.available}
  <GroupedList.Section
    headingLevel={2}
    header="Downloads"
    footer="Music on this iPhone plays without a connection. Download an album, a playlist or your favourites with the arrow beside Play. If your server can’t be reached when the app opens, it shows your downloads. Signing out removes them."
  >
    <GroupedList.Row label={songs(ready)} sublabel={detail || undefined}>
      {#snippet trailing()}
        <span class="text-muted-foreground">{formatBytesShort(library.bytes)}</span>
      {/snippet}
    </GroupedList.Row>
    {#if library.songs.size > 0}
      <GroupedList.Row
        onclick={() => (removeOpen = true)}
        label="Remove all downloads…"
        destructive
      />
    {/if}
  </GroupedList.Section>

  <AlertDialog.Root bind:open={removeOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Remove all downloads?</AlertDialog.Title>
        <AlertDialog.Description>
          {songs(library.songs.size)} will need a connection to play. Your library keeps them.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action variant="destructive" onclick={() => void removeAll()}>
          Remove all
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}

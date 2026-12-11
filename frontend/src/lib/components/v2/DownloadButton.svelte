<script lang="ts">
  import { ArrowDownToLine, CircleCheck, Loader2, RotateCw } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import type { ApiSong } from '#lib/api-client.ts';
  import { formatBytesShort } from '#lib/formatters.ts';
  import type { DownloadCollection } from '#lib/native/downloads.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';

  // Keeps an album, a playlist or the favourites on the phone. One button for the whole life of a
  // download: ask, watch, retry or bring up to date, remove. Draws nothing where there is no
  // device to keep music on (a browser, Android).
  type Props = { collection: DownloadCollection; songs: readonly ApiSong[] };
  const { collection, songs }: Props = $props();

  const status = $derived(downloadsStore.statusOf(collection.id, songs));
  const waitsForWifi = $derived(status.kind === 'working' && downloadsStore.library.waitsForWifi);
  const noSpace = $derived(
    status.kind === 'partial' &&
      songs.some((song) => downloadsStore.library.songs.get(song.id)?.failure === 'space')
  );
  const size = $derived(songs.reduce((sum, song) => sum + song.fileSizeBytes, 0));

  const label = $derived.by(() => {
    switch (status.kind) {
      case 'none':
        return `Download ${collection.title}`;
      case 'working':
        return `${waitsForWifi ? 'Waiting for Wi-Fi' : 'Downloading'}, ${status.ready} of ${status.total} songs`;
      case 'partial': {
        const missing = status.total - status.ready;
        return missing === 1
          ? 'Download the missing song'
          : `Download the missing ${missing} songs`;
      }
      case 'ready':
        return `${collection.title} is downloaded`;
    }
  });

  let removeOpen = $state(false);

  async function run(action: Promise<void>) {
    try {
      await action;
    } catch {
      toast.error('Couldn’t change your downloads');
    }
  }

  function press() {
    if (status.kind === 'working' || status.kind === 'ready') {
      removeOpen = true;
      return;
    }
    if (noSpace) toast.error('Your iPhone ran out of space', { description: 'Trying again.' });
    else {
      toast(`Downloading ${collection.title}`, {
        description: `${formatBytesShort(size)}, over Wi-Fi only.`
      });
    }
    void run(downloadsStore.keep(collection, songs));
  }
</script>

{#if downloadsStore.available && songs.length > 0}
  <Button
    variant={status.kind === 'ready' ? 'tinted' : 'gray'}
    size="icon-lg"
    class="size-11 shrink-0 rounded-full"
    aria-label={label}
    title={label}
    onclick={press}
  >
    {#if status.kind === 'ready'}
      <CircleCheck class="size-5" />
    {:else if status.kind === 'working' && !waitsForWifi}
      <Loader2 class="size-5 animate-spin" />
    {:else if status.kind === 'partial'}
      <RotateCw class="size-5" />
    {:else}
      <ArrowDownToLine class="size-5" />
    {/if}
  </Button>

  <AlertDialog.Root bind:open={removeOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>
          {status.kind === 'working' ? 'Stop this download?' : 'Remove this download?'}
        </AlertDialog.Title>
        <AlertDialog.Description>
          {#if status.kind === 'working'}
            {label}.
          {/if}
          “{collection.title}” stays in your library and plays with a connection.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Keep</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          onclick={() => void run(downloadsStore.remove(collection.id))}
        >
          Remove
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}

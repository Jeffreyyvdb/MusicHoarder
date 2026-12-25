<script lang="ts">
  import { Disc3, Music } from '@lucide/svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';

  type SharePreviewItem = {
    scope: 'song' | 'album';
    title: string;
    subtitle?: string | null;
    coverUrl?: string | null;
  };

  type Props = {
    item: SharePreviewItem;
  };

  const { item }: Props = $props();

  const isAlbum = $derived(item.scope === 'album');
</script>

<GroupedList.Row
  label={item.title}
  sublabel={[isAlbum ? 'Album' : 'Song', item.subtitle].filter(Boolean).join(' · ')}
>
  {#snippet leading()}
    {#if item.coverUrl}
      <Cover
        artist={item.subtitle ?? ''}
        title={item.title}
        coverUrl={item.coverUrl}
        size={44}
        corner={6}
        dprCap={3}
      />
    {:else}
      <span class="bg-muted text-muted-foreground grid size-11 place-items-center rounded-md">
        {#if isAlbum}<Disc3 class="size-5" aria-hidden="true" />{:else}<Music
            class="size-5"
            aria-hidden="true"
          />{/if}
      </span>
    {/if}
  {/snippet}
</GroupedList.Row>

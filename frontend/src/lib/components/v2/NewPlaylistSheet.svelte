<script lang="ts">
  import { goto } from '$app/navigation';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';

  // Name a new playlist, create it and open it.
  let { open = $bindable(false) }: { open?: boolean } = $props();

  async function createPlaylist(name: string) {
    const playlist = await playlistsStore.create(name);
    void goto(`/playlists/${playlist.id}`);
  }
</script>

<PlaylistNameSheet bind:open title="New Playlist" actionLabel="Create" onsubmit={createPlaylist} />

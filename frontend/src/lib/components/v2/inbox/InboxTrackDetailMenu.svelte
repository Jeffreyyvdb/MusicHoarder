<script lang="ts">
  import { goto } from '$app/navigation';
  import { Copy, History } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { copySongDossierWithToast } from './track-detail-actions';

  /** The dossier names files on the server, so it is for an admin and the demo. */
  type Props = { songId: number; showsDossier?: boolean };
  const { songId, showsDossier = true }: Props = $props();
</script>

{#if showsDossier}
  <DropdownMenu.Item onSelect={() => void copySongDossierWithToast(songId)}>
    <Copy /> Copy dossier
  </DropdownMenu.Item>
{/if}
<DropdownMenu.Item onSelect={() => void goto(`/track/${songId}`)}>
  <History /> View timeline
</DropdownMenu.Item>

<script lang="ts">
  import { goto } from '$app/navigation';
  import { Copy, History } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { copySongDossierWithToast } from './track-detail-actions';

  type Props = { songId: number };
  const { songId }: Props = $props();
</script>

<DropdownMenu.Item onSelect={() => void copySongDossierWithToast(songId)}>
  <Copy /> Copy dossier
</DropdownMenu.Item>
<DropdownMenu.Item onSelect={() => void goto(`/track/${songId}`)}>
  <History /> View timeline
</DropdownMenu.Item>

<script lang="ts">
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import type { NavBack } from '#lib/nav.ts';

  type Props = {
    title: string;
    back?: NavBack | null;
    retrying?: boolean;
    onRetry: () => void;
  };

  const { title, back, retrying = false, onRetry }: Props = $props();
</script>

<ScrollArea class="min-h-0 flex-1">
  <PageToolbarV2 {title} {back} />
  <LoadErrorState
    variant="empty"
    title="Couldn't load your library"
    detail="MusicHoarder couldn't reach the server. Your library is safe. Try again in a moment."
    {retrying}
    {onRetry}
  />
</ScrollArea>

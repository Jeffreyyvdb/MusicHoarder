<script lang="ts">
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';

  type Props = {
    failed: boolean;
    retrying: boolean;
    onRetry: () => void;
  };

  const { failed, retrying, onRetry }: Props = $props();
</script>

<!-- The settings document did not load: say so once, at the top of each section built from
     it, with the way out. -->
{#if failed}
  <GroupedList.Section
    footer="The paths, providers and switches here come from this server’s settings. Check that the server is running, then try again."
  >
    <LoadErrorState
      variant="row"
      grouped={false}
      title="Couldn’t load this server’s settings"
      retryLabel="Try again"
      {retrying}
      {onRetry}
    />
  </GroupedList.Section>
{/if}

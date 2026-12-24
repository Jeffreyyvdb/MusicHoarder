<script lang="ts">
  import { onMount } from 'svelte';
  import ProsePageView from '#lib/components/landing/ProsePageView.svelte';
  import JsonLd from '#lib/components/JsonLd.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { trackingChoice } from '#lib/analytics/tracking-choice.svelte.ts';
  import { privacyPage } from '#lib/content/prose-pages.ts';
  import { buildProsePageSchema } from '#lib/components/landing/structured-data.ts';

  // The choice is kept in the browser, which the server rendering this page cannot see.
  let mounted = $state(false);
  onMount(() => {
    mounted = true;
  });
</script>

<JsonLd data={buildProsePageSchema(privacyPage)} />
<ProsePageView page={privacyPage}>
  {#if mounted && trackingChoice.available}
    <div class="bg-background-grouped dark:bg-card mt-12 rounded-[18px]">
      <SwitchRow
        label="Share usage statistics"
        sublabel="Off stops all analytics in this browser, on every page of this site"
        checked={trackingChoice.allowed}
        onCheckedChange={(v) => trackingChoice.set(v)}
      />
    </div>
  {/if}
</ProsePageView>

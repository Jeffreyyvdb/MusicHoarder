<script lang="ts">
  import ProsePageView from '#lib/components/landing/ProsePageView.svelte';
  import JsonLd from '#lib/components/JsonLd.svelte';
  import { termsPage } from '#lib/content/prose-pages.ts';
  import { buildProsePageSchema } from '#lib/components/landing/structured-data.ts';
</script>

<JsonLd data={buildProsePageSchema(termsPage)} />
<ProsePageView page={termsPage} />

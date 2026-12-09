<script lang="ts">
  import type { Snippet } from 'svelte';
  import SkipLink from '#lib/components/SkipLink.svelte';
  import LandingNav from '#lib/components/landing/LandingNav.svelte';
  import Footer from '#lib/components/landing/Footer.svelte';

  type Props = { children: Snippet };
  const { children }: Props = $props();

  let mainEl = $state<HTMLElement | null>(null);
</script>

<!-- `overflow-x-clip`, not `hidden`: hidden makes the wrapper a scroll container, which would stop
     the sticky nav bar sticking to the viewport. -->
<div data-mh-public-shell="" class="bg-background text-foreground min-h-dvh overflow-x-clip">
  <SkipLink targetId="main-content" target={mainEl} />
  <LandingNav />
  <main bind:this={mainEl} id="main-content" tabindex="-1" class="focus-visible:outline-hidden">
    {@render children()}
  </main>
  <Footer />
</div>

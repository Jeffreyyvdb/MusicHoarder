<script lang="ts">
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
</script>

<!--
  Persistent off-screen live regions mounted once at the root layout so both nodes exist
  in the DOM on every route before any status or error text is written (WCAG 2.2 SC 4.1.3 / ARIA22 / ARIA19).
-->
<div class="sr-only" role="status" aria-live="polite" aria-atomic="true">
  {liveAnnouncer.politeMessage}
</div>
<div class="sr-only" role="alert" aria-live="assertive" aria-atomic="true">
  {liveAnnouncer.assertiveMessage}
</div>

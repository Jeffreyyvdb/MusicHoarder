<script lang="ts">
  import { onMount } from 'svelte';
  import { libraryOfflineAnnouncement } from '#lib/announcements.ts';
  import { createLibraryOfflinePoller } from '#lib/components/library-offline-poll.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  // The shell binds `visible` to suppress lower-priority banners (update notice)
  // while this one shows — at most one banner renders at a time.
  type Props = { visible?: boolean };
  let { visible = $bindable(false) }: Props = $props();

  const poller = createLibraryOfflinePoller();
  const availability = $derived(poller.availability);

  // Hidden until we've confirmed a directory is actually offline. A failed fetch
  // (e.g. API down in standalone dev) leaves `availability` null → nothing shows.
  const offline = $derived(
    availability !== null && (!availability.sourceAvailable || !availability.destinationAvailable)
  );

  $effect(() => {
    visible = offline;
  });

  const offlineLabel = $derived.by(() => {
    if (!availability) return '';
    const parts: string[] = [];
    if (!availability.sourceAvailable) parts.push('source');
    if (!availability.destinationAvailable) parts.push('destination');
    return parts.join(' and ');
  });

  let lastAnnounced: string | null = null;
  $effect(() => {
    if (!offline || !offlineLabel) {
      lastAnnounced = null;
      return;
    }
    const message = libraryOfflineAnnouncement(offlineLabel);
    if (message === lastAnnounced) return;
    lastAnnounced = message;
    liveAnnouncer.announce(message, { politeness: 'assertive', channel: 'banner-offline' });
  });

  onMount(() => poller.start());
</script>

<!--
  Slim hairline strip, not a tinted wall: one warning-orange dot carries the
  warning — the only orange in the shell chrome, so it stays legible as
  "something is actually wrong". The sentence says it too; colour is never the
  only carrier.
-->
{#if offline}
  <div
    data-mh-banner=""
    class="border-separator text-muted-foreground text-nav flex min-h-9 shrink-0 items-center gap-2.5 border-b px-4 py-1.5 sm:px-7"
  >
    <span class="bg-warning size-1.5 shrink-0 rounded-full" aria-hidden="true"></span>
    <p class="min-w-0 flex-1">
      <span class="text-foreground font-medium">Library {offlineLabel} directory unreachable</span>
      <span class="mx-1" aria-hidden="true">—</span>
      the pipeline is paused and resumes automatically when you reconnect.
    </p>
  </div>
{/if}

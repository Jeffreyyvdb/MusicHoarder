<script lang="ts">
  import { onMount } from 'svelte';
  import { page } from '$app/state';
  import { onApiMutation } from '#lib/api/core.ts';
  import { apiAction } from '#lib/analytics/api-actions.ts';
  import { watchClicks } from '#lib/analytics/clicks.ts';
  import '#lib/analytics/tracking-choice.svelte.ts';
  import {
    analyticsAvailable,
    describeSession,
    startAnalytics,
    startRecorder,
    trackControl,
    trackEvent
  } from '#lib/analytics/umami.ts';
  import { isInstalledApp } from '#lib/hooks/viewport-insets.svelte.ts';
  import { nativePlatform } from '#lib/native/shell.ts';

  // The one place usage analytics is wired up (#lib/analytics). Where the instance has it switched
  // off, nothing below runs: no script, no listener.

  onMount(() => {
    if (!analyticsAvailable()) return;
    const platform = nativePlatform();
    startAnalytics(platform ? `${platform}-app` : isInstalledApp() ? 'installed' : 'browser');
    const stopClicks = watchClicks(trackControl);
    const stopActions = onApiMutation(({ method, path, ok, status }) => {
      const action = apiAction(method, path);
      if (!action) return;
      if (ok) trackEvent(action);
      else trackEvent(`${action}-failed`, { status });
    });
    return () => {
      stopClicks();
      stopActions();
    };
  });

  const role = $derived(page.data.user?.role?.toLowerCase() ?? 'visitor');
  $effect(() => describeSession({ role }));

  // The recorder sends the page's address as it is, so it stays off the pages whose address is a
  // secret (a share, invite or sign-in link). It hides typed text itself; what else is private, the
  // chats and the pages and lists of people, is marked `rr-block` where it is shown.
  const recordable = $derived(
    !/^\/(share|share-target|invite|auth|login)(\/|$)/.test(page.url.pathname)
  );
  $effect(() => {
    if (recordable) startRecorder();
  });
</script>

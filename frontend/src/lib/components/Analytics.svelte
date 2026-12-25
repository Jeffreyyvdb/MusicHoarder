<script lang="ts">
  import { onMount } from 'svelte';
  import { beforeNavigate } from '$app/navigation';
  import { page } from '$app/state';
  import { onApiMutation } from '#lib/api/core.ts';
  import { apiAction } from '#lib/analytics/api-actions.ts';
  import { watchClicks } from '#lib/analytics/clicks.ts';
  import '#lib/analytics/tracking-choice.svelte.ts';
  import {
    analyticsAvailable,
    describeSession,
    isRecordablePath,
    startAnalytics,
    startRecorder,
    suspendRecorder,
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
  // secret (a share, invite or sign-in link). Suspend before client-side navigation commits so no
  // secret URL or DOM snapshot leaves the browser. It hides typed text itself; what else is
  // private, the chats and the pages and lists of people, is marked `rr-block` where it is shown.
  const recordable = $derived(isRecordablePath(page.url.pathname));

  beforeNavigate(({ to }) => {
    if (to && !isRecordablePath(to.url.pathname)) suspendRecorder();
  });

  let hasRecorded = false;
  $effect(() => {
    if (recordable) {
      hasRecorded = true;
      startRecorder();
    } else if (hasRecorded) {
      suspendRecorder();
    }
  });
</script>

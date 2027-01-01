<script lang="ts">
  import { toastPushResult } from '#lib/push/push-toast.ts';
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ScrobblingCard from '#lib/components/settings/ScrobblingCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import { trackingChoice } from '#lib/analytics/tracking-choice.svelte.ts';
  import { shortcutHelp } from '#lib/stores/shortcut-help.svelte.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    disablePush,
    enablePush,
    pushStatus as fetchPushStatus,
    pushUnblockHint,
    type PushState
  } from '#lib/push/web-push.ts';
  import { sendTestPush, type AppAlertCategory } from '#lib/api-client.ts';
  import { toast } from 'svelte-sonner';
  import { BellOff, Share } from '@lucide/svelte';

  type Props = {
    admin: boolean;
    demo: boolean;
    settingsState: SettingsState;
  };

  const { admin, demo, settingsState }: Props = $props();

  const user = $derived(page.data.user);
  const inApp = isNativeShell();
  const unblockHint = pushUnblockHint(inApp);

  // ── push notifications (per account on this device) ────────────────────────────
  let pushStatus = $state<PushState | null>(untrack(() => settingsState.account.pushStatus));
  let appAlertCategories = $state<AppAlertCategory[] | null>(
    untrack(() => settingsState.account.pushAppAlertCategories)
  );
  let pushWorking = $state(false);
  let pushTesting = $state(false);

  const chatsOffered = offersChats();
  const showNotifications = $derived(
    !!user &&
      !demo &&
      !!pushStatus &&
      pushStatus !== 'unsupported' &&
      (chatsOffered || appAlertCategories === null || appAlertCategories.length > 0)
  );
  const pushSublabel = $derived.by(() => {
    if (chatsOffered) return 'Messages, shared songs, and new releases';
    const hasAdmin = appAlertCategories?.includes('admin') ?? false;
    const hasReleases = appAlertCategories === null || appAlertCategories.includes('releases');
    if (hasAdmin && hasReleases) {
      return 'Account alerts and new releases from artists you follow on the web';
    }
    if (hasAdmin) return 'Account deletion requests and server alerts';
    return 'New releases from artists you follow on the web';
  });
  const pushFooter = $derived.by(() => {
    if (chatsOffered) return 'Saved per account on this device.';
    const hasReleases = appAlertCategories === null || appAlertCategories.includes('releases');
    return hasReleases
      ? 'Saved per account on this device. Manage followed artists on the web.'
      : 'Saved per account on this device.';
  });

  $effect(() => {
    if (!user || demo) return;
    if (settingsState.account.pushLoadedForUserId === user.id) return;
    let cancelled = false;
    const userId = user.id;
    void fetchPushStatus(userId).then((status) => {
      if (!cancelled) {
        pushStatus = status.state;
        appAlertCategories = status.appAlertCategories;
        settingsState.account.pushStatus = status.state;
        settingsState.account.pushAppAlertCategories = status.appAlertCategories;
        settingsState.account.pushLoadedForUserId = userId;
      }
    });
    return () => {
      cancelled = true;
    };
  });

  async function handlePushToggle(next: boolean) {
    if (!user || pushWorking) return;
    const userId = user.id;
    pushWorking = true;
    try {
      if (next) {
        // Called directly inside the change handler so iOS Safari accepts the user gesture.
        const result = await enablePush(userId);
        pushStatus = result;
        settingsState.account.pushStatus = result;
        toastPushResult(result);
      } else {
        await disablePush(userId);
        pushStatus = 'off';
        settingsState.account.pushStatus = 'off';
        toast.success('Notifications are off on this device');
      }
    } catch (e) {
      toast.error(
        e instanceof Error
          ? e.message
          : next
            ? 'Could not turn on notifications.'
            : 'Could not turn off notifications.'
      );
    } finally {
      pushWorking = false;
    }
  }

  async function handleTestPush() {
    if (pushTesting) return;
    pushTesting = true;
    try {
      const result = await sendTestPush();
      if (result.delivered === 0)
        toast.error('No device of yours is set up for notifications yet.');
      else toast.success('Test notification sent');
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not send a test notification.');
    } finally {
      pushTesting = false;
    }
  }
</script>

{#if user && !demo}
  <ScrobblingCard {admin} {settingsState} />
{/if}

<GroupedList.Section
  headingLevel={2}
  header="Star ratings"
  footer="Saved in this browser. Ratings you already gave are kept while this is off."
>
  <SwitchRow
    label="Show star ratings"
    sublabel="Rate songs from 1 to 5 stars, and use ratings to sort and in smart playlists"
    checked={ratingPrefs.enabled}
    onCheckedChange={(v) => ratingPrefs.setEnabled(v)}
  />
</GroupedList.Section>

<GroupedList.Section
  headingLevel={2}
  header="Keyboard"
  footer="Saved in this browser. Space, Escape, arrow keys, and Cmd/Ctrl shortcuts stay on."
>
  <SwitchRow
    label="Single-key shortcuts"
    sublabel="Playback (N, P, J, L, M, ⇧S, R), navigation (/, ?), video (K, F, I, M), inbox (⇧A, S, ⇧R), and album (H)"
    checked={shortcutPrefs.enabled}
    onCheckedChange={(v) => shortcutPrefs.setEnabled(v)}
  />
  <ActionRow label="View keyboard shortcuts" onclick={() => shortcutHelp.setOpen(true)} />
</GroupedList.Section>

{#if trackingChoice.available}
  <GroupedList.Section
    headingLevel={2}
    header="Privacy"
    footer="Which pages and buttons get used and how fast pages load, sent to this server’s own analytics, with a recording of the screen if it makes those. Not tied to your account. Off stops all of it in this browser."
  >
    <SwitchRow
      label="Share usage statistics"
      sublabel="Shows what is worth improving"
      checked={trackingChoice.allowed}
      onCheckedChange={(v) => trackingChoice.set(v)}
    />
  </GroupedList.Section>
{/if}

{#if showNotifications}
  <GroupedList.Section headingLevel={2} header="Notifications" footer={pushFooter}>
    {#if pushStatus === 'on' || pushStatus === 'off'}
      <SwitchRow
        label="Push notifications on this device"
        sublabel={pushSublabel}
        checked={pushStatus === 'on'}
        busy={pushWorking}
        onCheckedChange={handlePushToggle}
      />
      {#if pushStatus === 'on'}
        <ActionRow label="Send a test notification" onclick={handleTestPush} busy={pushTesting} />
      {/if}
    {:else if pushStatus === 'denied'}
      <GroupedList.Row icon={BellOff} label="Notifications are blocked" sublabel={unblockHint} />
    {:else if pushStatus === 'install'}
      <GroupedList.Row
        icon={Share}
        label="Get notified on this iPhone"
        sublabel="Add MusicHoarder to your Home Screen (Share → Add to Home Screen), then turn notifications on there."
      />
    {:else if pushStatus === 'unavailable'}
      <GroupedList.Row
        icon={BellOff}
        label="Notifications are unavailable"
        sublabel="Notifications are turned off on this server."
      />
    {/if}
  </GroupedList.Section>
{/if}

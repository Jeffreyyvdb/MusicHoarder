<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ScrobblingCard from '#lib/components/settings/ScrobblingCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import { trackingChoice } from '#lib/analytics/tracking-choice.svelte.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    clearPushAskDismissed,
    disablePush,
    enablePush,
    pushState,
    pushUnblockHint,
    type PushState
  } from '#lib/push/web-push.ts';
  import { sendTestPush } from '#lib/api-client.ts';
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
  let pushWorking = $state(false);
  let pushTesting = $state(false);

  $effect(() => {
    if (!user || demo) return;
    if (settingsState.account.pushLoadedForUserId === user.id) return;
    let cancelled = false;
    const userId = user.id;
    void pushState(userId).then((s) => {
      if (!cancelled) {
        pushStatus = s;
        settingsState.account.pushStatus = s;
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
        if (result === 'on') {
          clearPushAskDismissed(userId);
          toast.success('Notifications are on');
        } else if (result === 'denied') {
          toast.error(`Notifications are blocked. ${unblockHint}`);
        } else if (result === 'unavailable') {
          toast.error('Notifications are turned off.');
        }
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
  header="Keyboard"
  footer="Saved in this browser. Space, Escape, arrow keys, and Cmd/Ctrl shortcuts stay on."
>
  <SwitchRow
    label="Single-key shortcuts"
    sublabel="Player controls (K, F, I, M), inbox review (⇧A, S, ⇧R), and album view (H)"
    checked={shortcutPrefs.enabled}
    onCheckedChange={(v) => shortcutPrefs.setEnabled(v)}
  />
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

{#if user && !demo && pushStatus && pushStatus !== 'unsupported'}
  <GroupedList.Section
    headingLevel={2}
    header="Notifications"
    footer="Saved per account on this device."
  >
    {#if pushStatus === 'on' || pushStatus === 'off'}
      <SwitchRow
        label="Push notifications on this device"
        sublabel={offersChats()
          ? 'Messages, shared songs, and new releases'
          : 'New releases by artists you follow'}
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

<script lang="ts">
  import { tick } from 'svelte';
  import { Bell, BellOff, Share } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    clearPushAskDismissed,
    dismissPushAsk,
    enablePush,
    isPushAskDismissed,
    pushState,
    pushUnblockHint,
    type PushState
  } from '#lib/push/web-push.ts';

  // The ask for chat notifications, at the top of the chat list until they are on (or cannot be).
  // Asked from a button, never on load: iOS shows the permission prompt only inside a tap, and an
  // unprompted ask is how a site gets blocked for good. On an iPhone in a Safari tab the answer is
  // to add the app to the Home Screen first — web push only exists there.
  type Props = {
    userId: string;
    status?: PushState | null;
    onchange?: (state: PushState) => void;
    /** Invoked when focus was inside this banner right before dismissal or completion unmounts it. */
    onFocusLeave?: () => void;
  };
  const { userId, status: externalStatus = undefined, onchange, onFocusLeave }: Props = $props();

  // Blocked notifications are unblocked where they were blocked: the phone's settings for the
  // app, the browser's for a site.
  const unblockHint = pushUnblockHint(isNativeShell());

  let localStatus = $state<PushState | null>(null);
  let working = $state(false);
  let dismissed = $state(false);
  let sectionRef = $state<HTMLDivElement | null>(null);

  const effectiveStatus = $derived(externalStatus !== undefined ? externalStatus : localStatus);

  function hasFocusWithin(): boolean {
    return Boolean(
      typeof document !== 'undefined' &&
      sectionRef &&
      document.activeElement &&
      sectionRef.contains(document.activeElement)
    );
  }

  $effect(() => {
    // Re-read dismissal whenever userId or effectiveStatus changes (e.g. after re-enabling
    // from the More menu or Settings clears mh:push-ask-dismissed).
    void effectiveStatus;
    dismissed = isPushAskDismissed(userId);
  });

  $effect(() => {
    if (externalStatus !== undefined) return;
    let cancelled = false;
    void pushState(userId).then((s) => {
      if (!cancelled) localStatus = s;
    });
    return () => {
      cancelled = true;
    };
  });

  async function turnOn() {
    if (working) return;
    working = true;
    try {
      const next = await enablePush(userId);
      const shouldMoveFocus = hasFocusWithin();
      if (externalStatus === undefined) localStatus = next;
      if (next === 'on') {
        clearPushAskDismissed(userId);
        dismissed = false;
      }
      onchange?.(next);
      if (shouldMoveFocus) {
        if (next === 'denied') {
          await tick();
          sectionRef?.querySelector<HTMLElement>('button')?.focus();
        } else if (next !== 'off' && next !== 'install') {
          onFocusLeave?.();
        }
      }
      if (next === 'on') toast.success('Notifications are on');
      else if (next === 'denied') toast.error(`Notifications are blocked. ${unblockHint}`);
      else if (next === 'unavailable') toast.error('Notifications are turned off.');
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not turn on notifications.');
    } finally {
      working = false;
    }
  }

  function notNow() {
    const shouldMoveFocus = hasFocusWithin();
    dismissed = true;
    dismissPushAsk(userId);
    if (shouldMoveFocus) {
      onFocusLeave?.();
    }
  }
</script>

{#if effectiveStatus === 'off' && !dismissed}
  <GroupedList.Section
    bind:ref={sectionRef}
    footer="MusicHoarder tells you when someone sends you a message or a song."
  >
    <GroupedList.Row icon={Bell} label="Turn on notifications">
      {#snippet trailing()}
        <div class="flex items-center gap-1">
          <Button variant="ghost" class="text-muted-foreground h-11 md:h-8" onclick={notNow}
            >Not now</Button
          >
          <Button
            variant="gray"
            class="text-primary h-11 rounded-full md:h-8"
            onclick={turnOn}
            busy={working}
          >
            Turn on
          </Button>
        </div>
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>
{:else if effectiveStatus === 'install' && !dismissed}
  <GroupedList.Section bind:ref={sectionRef}>
    <GroupedList.Row
      icon={Share}
      label="Get notified on this iPhone"
      sublabel="Add MusicHoarder to your Home Screen (Share → Add to Home Screen), then turn notifications on there."
    >
      {#snippet trailing()}
        <Button variant="ghost" class="text-muted-foreground h-11 md:h-8" onclick={notNow}
          >Not now</Button
        >
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>
{:else if effectiveStatus === 'denied' && !dismissed}
  <GroupedList.Section bind:ref={sectionRef}>
    <GroupedList.Row icon={BellOff} label="Notifications are blocked" sublabel={unblockHint}>
      {#snippet trailing()}
        <Button variant="ghost" class="text-muted-foreground h-11 md:h-8" onclick={notNow}
          >OK</Button
        >
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>
{/if}

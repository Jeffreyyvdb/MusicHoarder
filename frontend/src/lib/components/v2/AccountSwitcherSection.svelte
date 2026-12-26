<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { Check, Loader2, Plus } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import {
    accountDisplayName,
    accountSubtitle,
    deviceAccounts,
    startAddAccount
  } from '#lib/auth/device-accounts.svelte.ts';
  import type { AccountView } from '#lib/api-client.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    headingLevel?: 2 | 3;
    footer?: string | Snippet;
    /** Inline error row (mobile account sheet) vs LoadErrorState card row (Settings). */
    errorVariant?: 'inline' | 'load-error-state';
    /** Checkmark for active account (sheet) vs Active/Switch text labels (Settings). */
    indicatorStyle?: 'check' | 'text';
    /** Announce loading and error transitions via `liveAnnouncer` (used by AccountPanel sheet). */
    announceStatus?: boolean;
  };

  const {
    headingLevel,
    footer,
    errorVariant = 'inline',
    indicatorStyle = 'check',
    announceStatus = false
  }: Props = $props();

  $effect(() => {
    untrack(() => {
      void deviceAccounts.ensureLoaded();
    });
  });

  let lastAccountsStatus: 'loading' | 'error' | null = null;
  $effect(() => {
    if (!announceStatus) return;
    const status =
      deviceAccounts.accounts === null ? (deviceAccounts.error ? 'error' : 'loading') : null;
    if (status === 'loading' && lastAccountsStatus !== 'loading') {
      liveAnnouncer.announce('Loading accounts…', {
        politeness: 'polite',
        channel: 'account-panel-loading'
      });
    } else if (status === 'error' && lastAccountsStatus !== 'error') {
      liveAnnouncer.announce('Couldn’t load accounts.', {
        politeness: 'assertive',
        channel: 'account-panel-error'
      });
    }
    lastAccountsStatus = status;
  });

  async function handleSwitch(account: AccountView) {
    if (account.isActive) return;
    await accountActions.switchAccountWithFeedback(account.userId);
  }
</script>

<GroupedList.Section {headingLevel} header="Accounts on this device" {footer}>
  {#if deviceAccounts.accounts === null}
    {#if deviceAccounts.error}
      {#if errorVariant === 'load-error-state'}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load the account list"
          retryLabel="Try again"
          onRetry={() => void deviceAccounts.retry()}
        />
      {:else}
        <GroupedList.Row onclick={() => void deviceAccounts.retry()} label="Couldn’t load accounts">
          {#snippet trailing()}
            <span class="text-body text-primary">Try again</span>
          {/snippet}
        </GroupedList.Row>
        <span class="sr-only" role="alert" aria-live="off">Couldn’t load accounts.</span>
      {/if}
    {:else}
      <GroupedList.Row
        role={announceStatus ? 'status' : undefined}
        aria-live={announceStatus ? 'off' : undefined}
        label="Loading accounts…"
      >
        {#snippet trailing()}
          <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
        {/snippet}
      </GroupedList.Row>
    {/if}
  {:else}
    {#each deviceAccounts.accounts as account (account.userId)}
      {@const accountName = accountDisplayName(account)}
      <GroupedList.Row
        class="rr-block"
        onclick={account.isActive ? undefined : () => handleSwitch(account)}
        busy={!account.isActive && accountActions.busy}
        label={accountName}
        sublabel={accountSubtitle(account)}
        aria-label={account.isActive ? undefined : `Switch to ${accountName}`}
      >
        {#snippet leading()}
          {@render avatar(accountName, account.email, 'size-8 text-nav')}
        {/snippet}
        {#snippet trailing()}
          {#if account.isActive}
            {#if indicatorStyle === 'text'}
              <span class="text-body text-muted-foreground md:text-sm">Active</span>
            {:else}
              <Check class="text-primary size-5" strokeWidth={2.5} aria-hidden="true" />
              <span class="sr-only">Signed in</span>
            {/if}
          {:else if accountActions.switchingTo === account.userId}
            <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
            <span class="sr-only">Switching…</span>
          {:else if indicatorStyle === 'text'}
            <span class="text-body text-primary md:text-sm">Switch</span>
          {/if}
        {/snippet}
      </GroupedList.Row>
    {/each}
  {/if}
  <GroupedList.Row onclick={startAddAccount} busy={accountActions.busy}>
    {#snippet leading()}
      <span aria-hidden="true" class="bg-muted grid size-8 place-items-center rounded-full">
        <Plus class="text-primary size-[18px]" strokeWidth={2.25} />
      </span>
    {/snippet}
    <span class={cn('text-body text-primary', indicatorStyle === 'text' && 'md:text-sm')}>
      Add account
    </span>
  </GroupedList.Row>
</GroupedList.Section>

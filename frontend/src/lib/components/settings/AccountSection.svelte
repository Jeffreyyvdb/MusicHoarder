<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { refreshAll } from '$app/navigation';
  import { page } from '$app/state';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import DownloadsCard from '#lib/components/settings/DownloadsCard.svelte';
  import InstallAppCard from '#lib/components/settings/InstallAppCard.svelte';
  import ScrobblingCard from '#lib/components/settings/ScrobblingCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { joinDescribedBy } from '#lib/components/settings/field-wiring.ts';
  import { fetchAndCachePasskeys } from '#lib/components/settings/section-cache-loaders.ts';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import {
    defaultPasskeyName,
    passkeyPlatform,
    passkeyUnlockPhrase,
    type PasskeyPlatform
  } from '#lib/components/settings/passkey-copy.ts';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { isPasskeySupported } from '#lib/webauthn-client.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    clearPushAskDismissed,
    disablePush,
    enablePush,
    pushState,
    pushUnblockHint,
    type PushState
  } from '#lib/push/web-push.ts';
  import {
    deletePasskey,
    listAccounts,
    listPasskeys,
    registerPasskey,
    sendTestPush,
    syncPasskeysWithPasswordManager,
    updateDisplayName,
    type AccountView,
    type PasskeyView
  } from '#lib/api-client.ts';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import { roleLabel } from '#lib/auth/capabilities.ts';
  import { formatDate } from '#lib/formatters.ts';
  import { toast } from 'svelte-sonner';
  import { BellOff, KeyRound, Loader2, Plus, Share, Trash2 } from '@lucide/svelte';

  type Props = {
    admin: boolean;
    demo: boolean;
    settingsState: SettingsState;
  };

  const { admin, demo, settingsState }: Props = $props();

  const user = $derived(page.data.user);
  const displayName = $derived(user ? user.displayName?.trim() || user.email : '');

  async function handleSignOut(allSessions = false) {
    await accountActions.signOutWithFeedback(allSessions);
  }
  let signOutEverywhereOpen = $state(false);

  // ── accounts on this browser (account switcher) ────────────────────────────────
  let browserAccounts = $state<AccountView[] | null>(
    untrack(() => settingsState.account.browserAccounts)
  );
  let accountsFailed = $state(untrack(() => settingsState.account.accountsFailed));
  // Not reactive on purpose: it only guards against a second request while one is in flight.
  let accountsInFlight = false;

  function loadBrowserAccounts() {
    if (accountsInFlight) return;
    accountsInFlight = true;
    void (async () => {
      try {
        const list = await listAccounts();
        browserAccounts = list;
        settingsState.account.browserAccounts = list;
        settingsState.account.accountsFailed = false;
      } catch {
        accountsFailed = true;
        settingsState.account.accountsFailed = true;
      } finally {
        accountsInFlight = false;
      }
    })();
  }

  // Fetched lazily when the Account section mounts — and again after "Try again",
  // which only clears the failure so this is the one place a fetch starts.
  $effect(() => {
    if (browserAccounts !== null || accountsFailed) return;
    loadBrowserAccounts();
  });

  async function handleSwitchAccount(account: AccountView) {
    if (account.isActive) return;
    await accountActions.switchAccountWithFeedback(account.userId);
  }

  // ── account name (admin-only; demo/member writes are rejected server-side) ─────
  const drafts = untrack(() => settingsState.drafts);
  const isEditingName = $derived(drafts.accountName !== null);
  let isSavingName = $state(false);
  let nameError = $state<string | null>(null);
  let nameRowRef = $state<HTMLElement | null>(null);

  function startEditName() {
    drafts.accountName = user?.displayName ?? '';
    nameError = null;
  }

  function closeEditName() {
    drafts.accountName = null;
    void tick().then(() => nameRowRef?.focus());
  }

  async function handleSaveName() {
    if (isSavingName) return;
    isSavingName = true;
    nameError = null;
    try {
      await updateDisplayName(drafts.accountName?.trim() || null);
      closeEditName();
      // Passkeys carry the account's display name; let the password manager show the new one.
      void syncPasskeysWithPasswordManager();
      // Session user lives in page.data — re-run the layout load so the account button and
      // this page pick up the new name.
      await refreshAll();
    } catch (err) {
      nameError = err instanceof Error ? err.message : 'Could not update the account name.';
    } finally {
      isSavingName = false;
    }
  }

  // Focus the field when editing starts (a tap on the Name row), as iOS does when a cell turns
  // into a text field.
  function focusOnMount(node: HTMLInputElement) {
    node.focus();
    node.select();
  }

  // ── passkeys (admin + member, each for their own account) ──────────────────────
  // A member enrols too: the ceremony endpoints act on the caller's own account and never take a
  // user id from the request. The demo stays out — its credentials are shared by every visitor.
  let passkeySupported = $state(false);
  // In the app shell passkeys are off (see isPasskeySupported); say so instead of blaming a browser.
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

  let platform = $state<PasskeyPlatform>('other');
  let passkeys = $state<PasskeyView[]>(untrack(() => settingsState.account.passkeys));
  let passkeysLoaded = $state(untrack(() => settingsState.account.passkeysLoaded));
  let passkeysFailed = $state(untrack(() => settingsState.account.passkeysFailed));
  let passkeysLoading = $state(false);
  // Not reactive on purpose: it only guards against a second request while one is in flight.
  let passkeysInFlight = false;
  let isAddingPasskey = $state(false);
  let passkeyError = $state<string | null>(null);
  // The passkey whose Remove confirm is open: one confirm per row, so the rows share this id.
  let removingPasskeyId = $state<string | null>(null);

  const canUsePasskeys = $derived(!demo);

  $effect(() => {
    passkeySupported = isPasskeySupported();
    platform = passkeyPlatform(navigator.userAgent ?? '', navigator.maxTouchPoints ?? 0);
  });

  function loadPasskeys() {
    if (passkeysInFlight) return;
    passkeysInFlight = true;
    passkeysLoading = true;
    void (async () => {
      try {
        const ok = await fetchAndCachePasskeys(settingsState.account, listPasskeys);
        if (ok) {
          passkeys = settingsState.account.passkeys;
          passkeysLoaded = true;
          passkeysFailed = false;
          // Opening the list is when a password manager can catch up with passkeys removed
          // elsewhere (another browser, the phone).
          void syncPasskeysWithPasswordManager();
        } else {
          passkeysFailed = settingsState.account.passkeysFailed;
        }
      } finally {
        passkeysLoading = false;
        passkeysInFlight = false;
      }
    })();
  }

  // Fetched lazily when the Account section mounts — and again after "Try again",
  // which only clears the failure so this is the one place a fetch starts.
  $effect(() => {
    if (!canUsePasskeys || passkeysLoaded || passkeysFailed) return;
    loadPasskeys();
  });

  async function handleAddPasskey() {
    isAddingPasskey = true;
    passkeyError = null;
    try {
      // Left empty, the passkey is named after the device it was made on ("iPhone"), which is
      // what the list needs to tell two of them apart later.
      const created = await registerPasskey(
        drafts.passkeyName.trim() || defaultPasskeyName(platform)
      );
      passkeys = [created, ...passkeys];
      settingsState.account.passkeys = passkeys;
      drafts.passkeyName = '';
      // The list never loaded, so it holds only the new passkey under an error: fetch the rest.
      if (passkeysFailed) loadPasskeys();
      void syncPasskeysWithPasswordManager();
    } catch (err) {
      passkeyError = err instanceof Error ? err.message : 'Could not add passkey.';
    } finally {
      isAddingPasskey = false;
    }
  }

  async function handleRemovePasskey(id: string) {
    passkeyError = null;
    try {
      await deletePasskey(id);
      passkeys = passkeys.filter((p) => p.id !== id);
      settingsState.account.passkeys = passkeys;
      // Otherwise the password manager keeps offering a passkey that can no longer sign in.
      void syncPasskeysWithPasswordManager();
      // The row just vanishes otherwise — say it was the removal, not a glitch.
      toast.success('Passkey removed');
    } catch (err) {
      passkeyError = err instanceof Error ? err.message : 'Could not remove passkey.';
    }
  }
</script>

{#if user}
  <!-- Who you are, centred like the head of an Apple Account page. -->
  <div class="flex flex-col items-center gap-1 px-4 pt-2 text-center">
    {@render avatar(displayName, user.email, 'size-20 text-title-1')}
    <p class="text-title-2 mt-2 max-w-full break-words">{displayName}</p>
    {#if displayName !== user.email}
      <p class="text-subheadline text-muted-foreground max-w-full break-all">{user.email}</p>
    {/if}
  </div>

  {#snippet profileFooter()}
    <div class="flex flex-col gap-2">
      {#if nameError}
        <StatusLine id="account-name-error" tone="error">{nameError}</StatusLine>
      {/if}
      {#if demo}
        <p>
          You’re signed in as the demo account. You can browse and play the seeded library, but the
          demo can’t change settings — scanning, editing, approving, deleting and the rest are
          turned off.
        </p>
      {:else}
        <p>You sign in with an emailed link or a passkey — there are no passwords.</p>
      {/if}
      {#if admin}
        <!-- Was a Privacy section holding one "Soon" row; the news fits in a sentence. -->
        <p>
          MusicHoarder ships no telemetry — track names, artists and paths never leave your server.
          An opt-in for anonymous pipeline-performance stats is coming.
        </p>
      {/if}
    </div>
  {/snippet}

  <GroupedList.Section footer={profileFooter}>
    {#if isEditingName}
      <FieldRow label="Name" for="account-name">
        {#snippet control({ describedBy })}
          <Input
            id="account-name"
            bind:value={drafts.accountName}
            placeholder="Account name"
            maxlength={100}
            autocomplete="name"
            enterkeyhint="done"
            disabled={isSavingName}
            oninput={() => (nameError = null)}
            aria-invalid={nameError ? true : undefined}
            aria-describedby={joinDescribedBy(
              nameError ? 'account-name-error' : undefined,
              describedBy
            )}
            onkeydown={(e) => {
              if (isSubmitEnter(e)) void handleSaveName();
              if (e.key === 'Escape') closeEditName();
            }}
            {@attach focusOnMount}
          />
          <div class="flex justify-end gap-2 pt-1">
            <Button
              variant="gray"
              class="h-11 rounded-full px-5 md:h-8 md:px-3"
              onclick={closeEditName}
              disabled={isSavingName}
            >
              Cancel
            </Button>
            <Button
              class="h-11 rounded-full px-5 md:h-8 md:px-3"
              onclick={handleSaveName}
              busy={isSavingName}
            >
              {#if isSavingName}
                <Loader2 class="size-4 animate-spin" />
              {/if}
              Save
            </Button>
          </div>
        {/snippet}
      </FieldRow>
    {:else if admin}
      <GroupedList.Row
        bind:ref={nameRowRef}
        label="Name"
        value={user.displayName?.trim() || 'Not set'}
        onclick={startEditName}
        aria-label="Name, {user.displayName?.trim() || 'not set'}. Edit"
        chevron
      />
    {:else}
      <GroupedList.Row label="Name" value={user.displayName?.trim() || user.email} />
    {/if}
    <GroupedList.Row label="Role" value={roleLabel(user.role)} />
  </GroupedList.Section>

  {#if !demo}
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

  {#if !demo && pushStatus && pushStatus !== 'unsupported'}
    <GroupedList.Section
      headingLevel={2}
      header="Notifications"
      footer="Saved per account on this device."
    >
      {#if pushStatus === 'on' || pushStatus === 'off'}
        <SwitchRow
          label="Push notifications on this device"
          sublabel="Messages, shared songs, and new releases"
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

  <GroupedList.Section
    headingLevel={2}
    header="Accounts on this device"
    footer="Sign in to each account once, then switch between them without signing out."
  >
    {#if browserAccounts === null}
      {#if accountsFailed}
        <LoadErrorState
          variant="row"
          grouped={false}
          title="Couldn’t load the account list"
          retryLabel="Try again"
          onRetry={() => {
            accountsFailed = false;
            settingsState.account.accountsFailed = false;
          }}
        />
      {:else}
        <GroupedList.Row label="Loading accounts…">
          {#snippet trailing()}
            <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
          {/snippet}
        </GroupedList.Row>
      {/if}
    {:else}
      {#each browserAccounts as account (account.userId)}
        {@const accountName = account.displayName?.trim() || account.email}
        <GroupedList.Row
          onclick={account.isActive ? undefined : () => handleSwitchAccount(account)}
          busy={!account.isActive && accountActions.busy}
          label={accountName}
          sublabel="{account.email} · {roleLabel(account.role)}"
          aria-label={account.isActive ? undefined : `Switch to ${accountName}`}
        >
          {#snippet leading()}
            {@render avatar(accountName, account.email, 'size-8 text-nav')}
          {/snippet}
          {#snippet trailing()}
            {#if account.isActive}
              <span class="text-body text-muted-foreground md:text-sm">Active</span>
            {:else if accountActions.switchingTo === account.userId}
              <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
              <span class="sr-only">Switching…</span>
            {:else}
              <span class="text-body text-primary md:text-sm">Switch</span>
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/each}
    {/if}
    <GroupedList.Row onclick={() => location.assign('/login?switch')} busy={accountActions.busy}>
      {#snippet leading()}
        <span aria-hidden="true" class="bg-muted grid size-8 place-items-center rounded-full">
          <Plus class="text-primary size-[18px]" strokeWidth={2.25} />
        </span>
      {/snippet}
      <span class="text-body text-primary md:text-sm">Add account</span>
    </GroupedList.Row>
  </GroupedList.Section>

  {#if canUsePasskeys}
    {#snippet passkeysFooter()}
      <div class="flex flex-col gap-2">
        {#if passkeyError}
          <StatusLine id="passkey-name-error" tone="error">{passkeyError}</StatusLine>
        {/if}
        <p>
          Sign in with {passkeyUnlockPhrase(platform)} — no email needed. Add one on each device you use.
          Keep an email that can receive sign-in links so you can always get back in.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section headingLevel={2} header="Passkeys" footer={passkeysFooter}>
      {#if !passkeySupported}
        <GroupedList.Row
          label={inApp
            ? 'Passkeys work in your browser, not in this app'
            : 'This browser doesn’t support passkeys'}
        />
      {:else}
        {#if passkeysFailed}
          <LoadErrorState
            variant="row"
            grouped={false}
            title="Couldn’t load your passkeys"
            retryLabel="Try again"
            onRetry={() => {
              passkeysFailed = false;
              settingsState.account.passkeysFailed = false;
            }}
          />
        {:else if passkeysLoading || !passkeysLoaded}
          <GroupedList.Row label="Loading passkeys…">
            {#snippet trailing()}
              <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
            {/snippet}
          </GroupedList.Row>
        {:else if passkeys.length === 0}
          <GroupedList.Row label="No passkeys yet" disabled />
        {:else}
          {#each passkeys as passkey (passkey.id)}
            <GroupedList.Row
              icon={KeyRound}
              label={passkey.displayName}
              sublabel="Added {formatDate(passkey.createdAtUtc)}{passkey.lastUsedAtUtc
                ? ` · last used ${formatDate(passkey.lastUsedAtUtc)}`
                : ''}"
            >
              {#snippet trailing()}
                <!-- A credential, not a list row: removing the last one can lock a passkey-only
                     person out, so it confirms like the purges. -->
                <AlertDialog.Root
                  bind:open={
                    () => removingPasskeyId === passkey.id,
                    (open) => (removingPasskeyId = open ? passkey.id : null)
                  }
                >
                  <AlertDialog.Trigger>
                    {#snippet child({ props })}
                      <Button
                        {...props}
                        variant="ghost"
                        size="icon"
                        class="text-destructive-text hover:text-destructive-text -my-2 -mr-2 pointer-coarse:size-11"
                        aria-label={`Remove passkey ${passkey.displayName}`}
                      >
                        <Trash2 class="size-[18px]" />
                      </Button>
                    {/snippet}
                  </AlertDialog.Trigger>
                  <AlertDialog.Content>
                    <AlertDialog.Header>
                      <AlertDialog.Title>Remove this passkey?</AlertDialog.Title>
                      <AlertDialog.Description>
                        “{passkey.displayName}” will no longer sign you in to this account.
                        {#if passkeys.length === 1}
                          It's your only passkey: after this you sign in with an emailed link.
                        {/if}
                      </AlertDialog.Description>
                    </AlertDialog.Header>
                    <AlertDialog.Footer>
                      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
                      <AlertDialog.Action
                        variant="destructive"
                        onclick={() => {
                          removingPasskeyId = null;
                          void handleRemovePasskey(passkey.id);
                        }}
                      >
                        Remove passkey
                      </AlertDialog.Action>
                    </AlertDialog.Footer>
                  </AlertDialog.Content>
                </AlertDialog.Root>
              {/snippet}
            </GroupedList.Row>
          {/each}
        {/if}
        <FieldRow label="New passkey name" for="passkey-name">
          {#snippet control({ describedBy })}
            <Input
              id="passkey-name"
              placeholder={defaultPasskeyName(platform)}
              autocapitalize="words"
              enterkeyhint="done"
              bind:value={drafts.passkeyName}
              oninput={() => (passkeyError = null)}
              aria-invalid={passkeyError ? true : undefined}
              aria-describedby={joinDescribedBy(
                passkeyError ? 'passkey-name-error' : undefined,
                describedBy
              )}
              onkeydown={(e) => {
                if (isSubmitEnter(e) && !isAddingPasskey) void handleAddPasskey();
              }}
            />
          {/snippet}
        </FieldRow>
        <ActionRow label="Add a passkey" onclick={handleAddPasskey} busy={isAddingPasskey} />
      {/if}
    </GroupedList.Section>
  {/if}

  <!-- Renders only in the iPhone app. -->
  <DownloadsCard />

  {#if !demo}
    <!-- Renders only in Safari on iPhone/iPad. -->
    <InstallAppCard />
  {/if}

  <GroupedList.Section
    footer="Sign out ends this account’s session here; if another account is remembered on this device you switch to it. Sign out everywhere ends all of this account’s sessions — the MusicHoarder app on your phones included — and forgets the other accounts remembered here."
  >
    <GroupedList.Row
      onclick={() => handleSignOut(false)}
      label="Sign out"
      destructive
      busy={accountActions.busy}
    >
      {#snippet trailing()}
        {#if accountActions.signingOut && !accountActions.signingOutAll}
          <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
          <span class="sr-only">Signing out…</span>
        {/if}
      {/snippet}
    </GroupedList.Row>
    <GroupedList.Row
      onclick={() => (signOutEverywhereOpen = true)}
      label="Sign out everywhere…"
      destructive
      busy={accountActions.busy}
    >
      {#snippet trailing()}
        {#if accountActions.signingOutAll}
          <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
          <span class="sr-only">Signing out…</span>
        {/if}
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>

  <AlertDialog.Root bind:open={signOutEverywhereOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Sign out everywhere?</AlertDialog.Title>
        <AlertDialog.Description>
          Every session of this account ends, the MusicHoarder app on your phones included.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          disabled={accountActions.busy}
          onclick={() => {
            signOutEverywhereOpen = false;
            void handleSignOut(true);
          }}
        >
          Sign out everywhere
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}

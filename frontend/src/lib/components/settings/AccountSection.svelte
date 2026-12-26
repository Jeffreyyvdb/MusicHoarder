<script lang="ts">
  import { trackingChoice } from '#lib/analytics/tracking-choice.svelte.ts';
  import { tick, untrack } from 'svelte';
  import { refreshAll } from '$app/navigation';
  import { page } from '$app/state';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import InstallAppCard from '#lib/components/settings/InstallAppCard.svelte';
  import MobilePairingCard from '#lib/components/settings/MobilePairingCard.svelte';
  import ExportDataCard from '#lib/components/settings/ExportDataCard.svelte';
  import DeleteAccountCard from '#lib/components/settings/DeleteAccountCard.svelte';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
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
  import { isPasskeySupported } from '#lib/webauthn-client.ts';
  import { isNativeShell } from '#lib/native/shell.ts';
  import {
    ApiError,
    deletePasskey,
    listAccounts,
    listPasskeys,
    registerPasskey,
    removeAccountPassword,
    setAccountPassword,
    syncPasskeysWithPasswordManager,
    updateDisplayName,
    type AccountView,
    type PasskeyView
  } from '#lib/api-client.ts';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import { roleLabel } from '#lib/auth/capabilities.ts';
  import { formatDate } from '#lib/formatters.ts';
  import { captureFocusHandoff, captureListRemovalHandoff } from '#lib/focus-handoff.ts';
  import { toast } from 'svelte-sonner';
  import { Eye, EyeOff, KeyRound, Loader2, Lock, Plus, Trash2 } from '@lucide/svelte';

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
  let passkeysSectionEl = $state<HTMLElement | null>(null);
  let addPasskeyRowRef = $state<HTMLElement | null>(null);
  let suppressPasskeyAutoFocusId: string | null = null;

  function activeAlertDialog(): HTMLElement | null {
    if (typeof document === 'undefined') return null;
    return document.activeElement?.closest<HTMLElement>('[role="alertdialog"]') ?? null;
  }

  function handlePasskeyDialogCloseAutoFocus(passkeyId: string, e: Event) {
    if (suppressPasskeyAutoFocusId !== passkeyId) return;
    e.preventDefault();
    suppressPasskeyAutoFocusId = null;
  }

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
    const removedIndex = passkeys.findIndex((p) => p.id === id);
    suppressPasskeyAutoFocusId = id;
    const handoff = captureListRemovalHandoff({
      containers: [passkeysSectionEl, activeAlertDialog()],
      keys: passkeys.map((p) => p.id),
      removedIndex,
      resolveItem: (key) =>
        passkeysSectionEl?.querySelector<HTMLElement>(`[data-passkey-remove="${key}"]`),
      fallbacks: [() => document.getElementById('passkey-name'), () => addPasskeyRowRef]
    });
    removingPasskeyId = null;
    try {
      await deletePasskey(id);
      passkeys = passkeys.filter((p) => p.id !== id);
      settingsState.account.passkeys = passkeys;
      // Otherwise the password manager keeps offering a passkey that can no longer sign in.
      void syncPasskeysWithPasswordManager();
      // The row just vanishes otherwise — say it was the removal, not a glitch.
      toast.success('Passkey removed');
      await handoff.complete();
    } catch (err) {
      passkeyError =
        err instanceof ApiError && err.status === 409
          ? 'This passkey is your only way to sign in. Set a password or add another passkey first.'
          : err instanceof Error
            ? err.message
            : 'Could not remove passkey.';
      await handoff.moveAfterTick([
        () => passkeysSectionEl?.querySelector<HTMLElement>(`[data-passkey-remove="${id}"]`),
        () => document.getElementById('passkey-name'),
        () => addPasskeyRowRef
      ]);
    }
  }

  // ── local password (admin + member; demo stays read-only) ──────────────────────
  const MIN_PASSWORD_LENGTH = 12;
  let isEditingPassword = $state(false);
  let currentPassword = $state('');
  let newPassword = $state('');
  let confirmPassword = $state('');
  let revokeOtherSessions = $state(false);
  let showCurrentPassword = $state(false);
  let showNewPassword = $state(false);
  let isSavingPassword = $state(false);
  let isRemovingPassword = $state(false);
  let passwordError = $state<string | null>(null);
  let removePasswordOpen = $state(false);
  let removeCurrentPassword = $state('');
  let removePasswordError = $state<string | null>(null);
  let passwordSectionEl = $state<HTMLElement | null>(null);
  let passwordActionRowRef = $state<HTMLElement | null>(null);
  let suppressRemovePasswordAutoFocus = false;

  const hasPassword = $derived(Boolean(user?.hasPassword));
  const emailDeliveryConfigured = $derived(user?.emailDeliveryConfigured);
  // The server refuses to remove a passkey that is the only way in.
  const onlySignInWay = $derived(
    passkeys.length === 1 && !hasPassword && emailDeliveryConfigured === false
  );
  const canRemovePassword = $derived(
    Boolean(emailDeliveryConfigured) || (passkeysLoaded && passkeys.length > 0)
  );

  function passwordSectionHeader(): HTMLElement | null {
    return passwordSectionEl?.querySelector<HTMLElement>('h2') ?? null;
  }

  function handleRemovePasswordCloseAutoFocus(e: Event) {
    if (!suppressRemovePasswordAutoFocus) return;
    e.preventDefault();
    suppressRemovePasswordAutoFocus = false;
  }

  function openPasswordEditor() {
    const handoff = captureFocusHandoff(passwordSectionEl);
    currentPassword = '';
    newPassword = '';
    confirmPassword = '';
    revokeOtherSessions = false;
    showCurrentPassword = false;
    showNewPassword = false;
    passwordError = null;
    isEditingPassword = true;
    void handoff.moveAfterTick([
      () => document.getElementById('account-current-password'),
      () => document.getElementById('account-new-password')
    ]);
  }

  function closePasswordEditor(restoreFocus = true) {
    const handoff = restoreFocus ? captureFocusHandoff(passwordSectionEl) : null;
    currentPassword = '';
    newPassword = '';
    confirmPassword = '';
    revokeOtherSessions = false;
    passwordError = null;
    isEditingPassword = false;
    if (handoff) {
      void handoff.moveAfterTick([() => passwordActionRowRef, () => passwordSectionHeader()]);
    }
  }

  async function handleSavePassword() {
    if (isSavingPassword || !user) return;
    passwordError = null;

    if (hasPassword && !currentPassword) {
      passwordError = 'Enter your current password.';
      return;
    }
    if (newPassword.length < MIN_PASSWORD_LENGTH) {
      passwordError = `Password must be at least ${MIN_PASSWORD_LENGTH} characters.`;
      return;
    }
    if (newPassword !== confirmPassword) {
      passwordError = 'New passwords do not match.';
      return;
    }

    const handoff = captureFocusHandoff(passwordSectionEl);
    const wasRotating = hasPassword;
    isSavingPassword = true;
    try {
      const result = await setAccountPassword({
        currentPassword: wasRotating ? currentPassword : null,
        newPassword,
        revokeOtherSessions
      });
      if (result.ok) {
        closePasswordEditor(false);
        toast.success(wasRotating ? 'Password updated' : 'Password set');
        await refreshAll();
        await handoff.moveAfterTick([() => passwordActionRowRef, () => passwordSectionHeader()]);
        return;
      }
      const messages: Record<string, string> = {
        current_password_required: 'Enter your current password.',
        invalid_current_password: 'Current password is incorrect.',
        too_many_attempts: 'Too many failed attempts. Wait a few minutes and try again.',
        password_too_short: `Password must be at least ${MIN_PASSWORD_LENGTH} characters.`,
        password_too_long: 'Password is too long.',
        demo_read_only: 'The demo account cannot change password settings.'
      };
      passwordError = messages[result.code] ?? 'Could not update your password. Please try again.';
    } catch {
      passwordError = "Couldn't reach the server. Check your connection and try again.";
    } finally {
      isSavingPassword = false;
    }
  }

  async function handleRemovePassword() {
    if (isRemovingPassword || !user) return;
    const handoff = captureFocusHandoff([passwordSectionEl, activeAlertDialog()]);
    removePasswordError = null;
    isRemovingPassword = true;
    try {
      const result = await removeAccountPassword(removeCurrentPassword);
      if (result.ok) {
        suppressRemovePasswordAutoFocus = true;
        removePasswordOpen = false;
        closePasswordEditor(false);
        toast.success('Password removed');
        await refreshAll();
        await handoff.moveAfterTick([() => passwordActionRowRef, () => passwordSectionHeader()]);
        return;
      }
      const messages: Record<string, string> = {
        current_password_required: 'Enter your current password.',
        invalid_current_password: 'Current password is incorrect.',
        too_many_attempts: 'Too many failed attempts. Wait a few minutes and try again.',
        no_fallback_signin_method:
          'Add a passkey or configure email delivery before removing your password so you cannot be locked out.',
        demo_read_only: 'The demo account cannot change password settings.'
      };
      removePasswordError =
        messages[result.code] ?? 'Could not remove your password. Please try again.';
    } catch {
      removePasswordError = "Couldn't reach the server. Check your connection and try again.";
    } finally {
      isRemovingPassword = false;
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
      {:else if hasPassword}
        <p>You sign in with your password, an emailed link, or a passkey.</p>
      {:else}
        <p>
          You sign in with an emailed link or a passkey — you can also set a local password below.
        </p>
      {/if}
      {#if admin}
        <!-- Was a Privacy section holding one "Soon" row; the news fits in a sentence. -->
        <p>
          MusicHoarder sends nothing about you or your library back to its maker. An opt-in for
          anonymous pipeline-performance stats is coming.
          {#if trackingChoice.available}
            This server keeps its own usage statistics, which you can turn off in Preferences.
          {/if}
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
            busy={isSavingName}
            oninput={() => (nameError = null)}
            aria-invalid={nameError ? true : undefined}
            aria-describedby={joinDescribedBy(
              nameError ? 'account-name-error' : undefined,
              describedBy
            )}
            onkeydown={(e) => {
              if (isSubmitEnter(e) && !isSavingName) void handleSaveName();
              if (e.key === 'Escape' && !isSavingName) closeEditName();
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

  {#if !demo}
    {#snippet passwordFooter()}
      <div class="flex flex-col gap-2">
        {#if passwordError}
          <StatusLine id="account-password-error" tone="error">{passwordError}</StatusLine>
        {/if}
        {#if hasPassword}
          <p>
            A local password lets you sign in from any browser or installed web app without waiting
            for an email.
            {#if !canRemovePassword && passkeysLoaded}
              Add a passkey or configure email delivery before removing it.
            {/if}
          </p>
        {:else}
          <p>
            Optional. Set a local password (at least {MIN_PASSWORD_LENGTH} characters) to sign in without
            an email link or passkey.
          </p>
        {/if}
      </div>
    {/snippet}

    <GroupedList.Section
      bind:ref={passwordSectionEl}
      headingLevel={2}
      header="Password"
      headerTabIndex={-1}
      footer={passwordFooter}
    >
      {#if isEditingPassword}
        {#if hasPassword}
          <FieldRow label="Current password" for="account-current-password">
            {#snippet control({ describedBy })}
              <div class="relative">
                <Input
                  id="account-current-password"
                  type={showCurrentPassword ? 'text' : 'password'}
                  autocomplete="current-password"
                  enterkeyhint="next"
                  placeholder="Enter your current password"
                  bind:value={currentPassword}
                  oninput={() => (passwordError = null)}
                  aria-invalid={passwordError ? true : undefined}
                  aria-describedby={joinDescribedBy(
                    passwordError ? 'account-password-error' : undefined,
                    describedBy
                  )}
                  class="pr-10"
                />
                <button
                  type="button"
                  onclick={() => (showCurrentPassword = !showCurrentPassword)}
                  aria-label={showCurrentPassword
                    ? 'Hide current password'
                    : 'Show current password'}
                  class="text-muted-foreground hover:text-foreground focus-visible:ring-ring absolute inset-y-0 right-0 flex items-center px-3 focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  {#if showCurrentPassword}
                    <EyeOff class="size-4" aria-hidden="true" />
                  {:else}
                    <Eye class="size-4" aria-hidden="true" />
                  {/if}
                </button>
              </div>
            {/snippet}
          </FieldRow>
        {/if}
        <FieldRow label="New password" for="account-new-password">
          {#snippet control({ describedBy })}
            <div class="relative">
              <Input
                id="account-new-password"
                type={showNewPassword ? 'text' : 'password'}
                autocomplete="new-password"
                enterkeyhint="next"
                minlength={MIN_PASSWORD_LENGTH}
                placeholder="At least {MIN_PASSWORD_LENGTH} characters"
                bind:value={newPassword}
                oninput={() => (passwordError = null)}
                aria-invalid={passwordError ? true : undefined}
                aria-describedby={joinDescribedBy(
                  passwordError ? 'account-password-error' : undefined,
                  describedBy
                )}
                class="pr-10"
              />
              <button
                type="button"
                onclick={() => (showNewPassword = !showNewPassword)}
                aria-label={showNewPassword ? 'Hide new password' : 'Show new password'}
                class="text-muted-foreground hover:text-foreground focus-visible:ring-ring absolute inset-y-0 right-0 flex items-center px-3 focus-visible:ring-2 focus-visible:outline-hidden"
              >
                {#if showNewPassword}
                  <EyeOff class="size-4" aria-hidden="true" />
                {:else}
                  <Eye class="size-4" aria-hidden="true" />
                {/if}
              </button>
            </div>
          {/snippet}
        </FieldRow>
        <FieldRow label="Confirm new password" for="account-confirm-password">
          {#snippet control({ describedBy })}
            <Input
              id="account-confirm-password"
              type={showNewPassword ? 'text' : 'password'}
              autocomplete="new-password"
              enterkeyhint="done"
              minlength={MIN_PASSWORD_LENGTH}
              placeholder="Re-enter your new password"
              bind:value={confirmPassword}
              oninput={() => (passwordError = null)}
              aria-invalid={passwordError ? true : undefined}
              aria-describedby={joinDescribedBy(
                passwordError ? 'account-password-error' : undefined,
                describedBy
              )}
              onkeydown={(e) => {
                if (isSubmitEnter(e)) void handleSavePassword();
                if (e.key === 'Escape') closePasswordEditor();
              }}
            />
          {/snippet}
        </FieldRow>
        <SwitchRow
          label="Sign out other devices"
          sublabel="End active sessions on other browsers and phones"
          checked={revokeOtherSessions}
          onCheckedChange={(v) => (revokeOtherSessions = v)}
        />
        <GroupedList.Row>
          <div class="flex w-full justify-end gap-2">
            <Button
              variant="gray"
              class="h-11 rounded-full px-5 md:h-8 md:px-3"
              onclick={() => closePasswordEditor()}
              busy={isSavingPassword}
            >
              Cancel
            </Button>
            <Button
              class="h-11 rounded-full px-5 md:h-8 md:px-3"
              onclick={handleSavePassword}
              busy={isSavingPassword}
            >
              {#if isSavingPassword}
                <Loader2 class="size-4 animate-spin" />
              {/if}
              {hasPassword ? 'Update password' : 'Save password'}
            </Button>
          </div>
        </GroupedList.Row>
      {:else if hasPassword}
        <GroupedList.Row icon={Lock} label="Local password" value="Set" />
        <ActionRow
          bind:ref={passwordActionRowRef}
          label="Change password"
          onclick={openPasswordEditor}
        />
        <AlertDialog.Root
          bind:open={removePasswordOpen}
          onOpenChange={(open) => {
            if (open) {
              removeCurrentPassword = '';
              removePasswordError = null;
              suppressRemovePasswordAutoFocus = false;
            }
          }}
        >
          <AlertDialog.Trigger>
            {#snippet child({ props })}
              <GroupedList.Row
                {...props}
                label="Remove password"
                destructive
                busy={isRemovingPassword}
              >
                {#snippet trailing()}
                  {#if isRemovingPassword}
                    <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
                    <span class="sr-only">Removing password…</span>
                  {/if}
                {/snippet}
              </GroupedList.Row>
            {/snippet}
          </AlertDialog.Trigger>
          <AlertDialog.Content onCloseAutoFocus={handleRemovePasswordCloseAutoFocus}>
            <AlertDialog.Header>
              <AlertDialog.Title>Remove your password?</AlertDialog.Title>
              <AlertDialog.Description>
                {#if passkeys.length > 0 && emailDeliveryConfigured}
                  You will still be able to sign in with your passkey or an emailed link.
                {:else if passkeys.length > 0}
                  You will still be able to sign in with your passkey.
                {:else if emailDeliveryConfigured}
                  You will still be able to sign in with an emailed link.
                {:else}
                  This server has no email delivery configured and you have no passkey enrolled, so
                  removing your password is blocked until you add a passkey or configure email
                  delivery.
                {/if}
              </AlertDialog.Description>
            </AlertDialog.Header>
            <div class="flex flex-col gap-2">
              <Label for="remove-current-password">Current password</Label>
              <Input
                id="remove-current-password"
                type="password"
                autocomplete="current-password"
                enterkeyhint="done"
                bind:value={removeCurrentPassword}
                oninput={() => (removePasswordError = null)}
                onkeydown={(e) => {
                  if (isSubmitEnter(e)) void handleRemovePassword();
                }}
                aria-invalid={removePasswordError ? true : undefined}
                aria-describedby={joinDescribedBy(
                  removePasswordError ? 'remove-password-error' : undefined,
                  'remove-password-hint'
                )}
              />
              <p id="remove-password-hint" class="text-muted-foreground text-xs">
                Forgot it? Leave this empty if you signed in within the last 15 minutes. Otherwise
                sign out and sign in again with a link or passkey first.
              </p>
              {#if removePasswordError}
                <StatusLine id="remove-password-error" tone="error">
                  {removePasswordError}
                </StatusLine>
              {/if}
            </div>
            <AlertDialog.Footer>
              <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
              <AlertDialog.Action
                variant="destructive"
                busy={isRemovingPassword}
                onclick={(e) => {
                  e.preventDefault();
                  void handleRemovePassword();
                }}
              >
                Remove password
              </AlertDialog.Action>
            </AlertDialog.Footer>
          </AlertDialog.Content>
        </AlertDialog.Root>
      {:else}
        <GroupedList.Row label="No password set" disabled />
        <ActionRow
          bind:ref={passwordActionRowRef}
          label="Set a password"
          onclick={openPasswordEditor}
        />
      {/if}
    </GroupedList.Section>
  {/if}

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

    <GroupedList.Section
      bind:ref={passkeysSectionEl}
      headingLevel={2}
      header="Passkeys"
      footer={passkeysFooter}
    >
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
                    (open) => {
                      if (open && suppressPasskeyAutoFocusId === passkey.id) {
                        suppressPasskeyAutoFocusId = null;
                      }
                      removingPasskeyId = open ? passkey.id : null;
                    }
                  }
                >
                  <AlertDialog.Trigger>
                    {#snippet child({ props })}
                      <Button
                        {...props}
                        data-passkey-remove={passkey.id}
                        variant="ghost"
                        size="icon"
                        class="text-destructive-text hover:text-destructive-text -my-2 -mr-2 pointer-coarse:size-11"
                        aria-label={`Remove passkey ${passkey.displayName}`}
                      >
                        <Trash2 class="size-[18px]" />
                      </Button>
                    {/snippet}
                  </AlertDialog.Trigger>
                  <AlertDialog.Content
                    onCloseAutoFocus={(e) => handlePasskeyDialogCloseAutoFocus(passkey.id, e)}
                  >
                    <AlertDialog.Header>
                      <AlertDialog.Title>Remove this passkey?</AlertDialog.Title>
                      <AlertDialog.Description>
                        “{passkey.displayName}” will no longer sign you in to this account.
                        {#if onlySignInWay}
                          It's your only way to sign in. Set a password or add another passkey
                          first.
                        {:else if passkeys.length === 1}
                          {#if hasPassword && emailDeliveryConfigured}
                            It's your only passkey: after this you can still sign in with your
                            password or an emailed link.
                          {:else if hasPassword}
                            It's your only passkey: after this you can still sign in with your local
                            password.
                          {:else}
                            It's your only passkey: after this you sign in with an emailed link.
                          {/if}
                        {/if}
                      </AlertDialog.Description>
                    </AlertDialog.Header>
                    <AlertDialog.Footer>
                      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
                      <AlertDialog.Action
                        variant="destructive"
                        disabled={onlySignInWay}
                        onclick={() => void handleRemovePasskey(passkey.id)}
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
              maxlength={100}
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
        <ActionRow
          bind:ref={addPasskeyRowRef}
          label="Add a passkey"
          onclick={handleAddPasskey}
          busy={isAddingPasskey}
        />
      {/if}
    </GroupedList.Section>
  {/if}

  {#if !demo}
    <!-- Visible on desktop and mobile browsers for QR pairing and Quick Connect approval. -->
    <MobilePairingCard />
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

  <ExportDataCard {demo} />

  <DeleteAccountCard {demo} userId={user.id} email={user.email} />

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
          busy={accountActions.busy}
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

<script lang="ts" module>
  import { cn } from '#lib/utils.ts';
  import { listAccounts, type AccountView } from '#lib/api-client.ts';

  // Module scope, not component scope: the sheet and the menu mount this panel only while open,
  // and the desktop top bar and a phone's tab roots each carry their own AccountButton. One fetch
  // per page load serves all of them. The list only changes through a login, a switch or a
  // logout, and each of those hard-reloads the page, which is what empties this cache.
  let accounts = $state<AccountView[] | null>(null);
  let accountsError = $state(false);
  let accountsLoading = false;

  function loadAccounts(): void {
    if (accounts !== null || accountsLoading) return;
    accountsLoading = true;
    accountsError = false;
    listAccounts()
      .then((list) => (accounts = list))
      .catch(() => (accountsError = true))
      .finally(() => (accountsLoading = false));
  }
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { setMode, userPrefersMode } from 'mode-watcher';
  import { DropdownMenu as DropdownMenuPrimitive } from 'bits-ui';
  import {
    AudioLines,
    Bug,
    Check,
    Download,
    ExternalLink,
    FolderSync,
    HardDrive,
    Inbox,
    Loader2,
    LogOut,
    Plus,
    Server,
    Settings,
    SlidersHorizontal,
    UserPlus,
    Workflow
  } from '@lucide/svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import {
    SegmentedControl,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import { isAdmin, roleLabel } from '#lib/auth/capabilities.ts';
  import { navGroupsFor } from '#lib/nav.ts';
  import { isHostedService } from '#lib/hosted-service.ts';
  import { canChangeServer } from '#lib/native/shell.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { inboxBadgeCount } from '#lib/stores/nav-badges.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { storageSummary, watchedFolders, watchingLabel } from '#lib/storage-usage-meta.ts';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { hardwareMode } from '#lib/hardware/hardware-mode.svelte.ts';
  import { glassMode } from '#lib/glass/glass-mode.svelte.ts';
  import { looping } from '#lib/looping.svelte.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  // The account panel: who you are, the other accounts this browser remembers, the
  // appearance override, the admin's storage and folder status, the version, and sign out. One
  // body, two presentations — a grouped sheet on a phone (AccountButton wraps it in a
  // BottomSheet) and a menu on desktop (a DropdownMenu) — so the two can't drift in what they
  // offer. Members reach Settings, account switching and sign out ONLY through here and the
  // palette, so nothing below may be gated off for them except the admin status rows.
  type Props = {
    presentation: 'sheet' | 'menu';
    /** Close the sheet / menu (a row that navigates closes its container first). */
    close: () => void;
    /** Hand off to the storage breakdown dialog (the container closes, the dialog opens). */
    onstorage: () => void;
    /** Hand off to the change-server dialog (the container closes, the dialog opens). */
    onchangeserver: () => void;
  };

  const { presentation, close, onstorage, onchangeserver }: Props = $props();

  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  // The nav rather than canRequestMusic: the demo sees a requester's Add pages and can add nothing.
  const showRequestsSection = $derived(!admin && navGroupsFor(user).some((g) => g.id === 'add'));
  const pipelineRunning = $derived(admin && pipelineOverlay.isAnyRunning);
  // No count: the live stream's stage counters have different scopes, so none of them is an
  // honest "tracks left".
  const pipelineSublabel = $derived(pipelineRunning ? 'Running…' : undefined);
  const inboxPending = $derived(inboxBadgeCount() ?? 0);
  const version = $derived(
    appVersionStore.current ?? (page.data.appVersion as string | null | undefined) ?? null
  );
  const hosting = $derived(isHostedService(page.url) ? '' : '· self-hosted');
  const name = $derived(user ? user.displayName?.trim() || user.email : '');

  // Lazy: nothing is fetched until the panel first opens. Storage and folders are admin-only
  // chrome — the chrome treats Demo as a non-admin (their endpoints would 403 or read empty). The
  // folders come from the overview the shell already fetched (it hands it to the pipeline store),
  // so opening this never sends a second /overview.
  $effect(() => {
    untrack(() => {
      loadAccounts();
      if (admin) storageUsage.ensureLoaded();
    });
  });

  let lastAccountsStatus: 'loading' | 'error' | null = null;
  $effect(() => {
    const status = accounts === null ? (accountsError ? 'error' : 'loading') : null;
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

  function addAccount() {
    // A hard navigation: /login?switch parks this session, then the sign-in reloads the app.
    location.assign('/login?switch');
  }

  function signOut() {
    // Sign-out without a parked account to fall back to is a soft navigation to /login, so the
    // module cache would outlive the session; drop it only after the server confirms sign-out.
    void accountActions.signOutWithFeedback(false, {
      onBeforeNavigate: () => {
        accounts = null;
      }
    });
  }

  // The app shell asks for its server on first start; this takes the user back to that question.
  // Not a reactive read: the bridge is there from the page's first script or not at all.
  const serverChangeable = canChangeServer();
  const serverHost = typeof location === 'undefined' ? '' : location.host;

  // Looping, the problem reporter (#lib/looping.svelte.ts), only on a device that holds a key. On a
  // phone its floating button is hidden (it would cover the tab bar), so this is the way in. It
  // screenshots the page as it opens, so it waits for this sheet or menu to finish leaving.
  function reportProblem() {
    close();
    looping.open(presentation === 'sheet' ? 450 : 200);
  }

  // ── storage (admin) ─────────────────────────────────────────────────────────
  // The same snapshot, figure and bar as the sidebar footer and the Manage hub (storageSummary).
  const storage = $derived(storageSummary(storageUsage.snapshot, storageUsage.computing));
  const storageLabel = $derived(storage?.label ?? '');
  const storageSegments = $derived(storage?.segments ?? []);

  // ── watched folders (admin) ─────────────────────────────────────────────────
  const folders = $derived(watchedFolders(pipelineOverlay.overview));
  const watching = $derived(watchingLabel(folders.length));

  // ── appearance ──────────────────────────────────────────────────────────────
  // A deliberate HIG departure kept from the old top bar. It defaults to System and
  // keeps that option, so the OS stays the source of truth unless someone overrides it.
  type Appearance = 'system' | 'light' | 'dark';
  const appearanceItems: SegmentedControlItem<Appearance>[] = [
    { value: 'system', label: 'System' },
    { value: 'light', label: 'Light' },
    { value: 'dark', label: 'Dark' }
  ];
  const appearance = $derived<Appearance>(userPrefersMode.current ?? 'system');

  function accountSubtitle(account: AccountView): string {
    return isAdmin(account) ? account.email : `${account.email} · ${roleLabel(account.role)}`;
  }

  // The hardware skin's design is Shu Ding's SPEC-01 (MIT); the menu credits it with a link.
  const SPEC01_URL = 'https://github.com/shuding/spec-01';
  // The Glass theme is Bilal Abdullah Gürşen's Liquid Glass UI (MIT), ported to Svelte.
  const LIQUID_GLASS_URL = 'https://github.com/bilalgursen/liquid-glass';
  const glassSublabel = $derived(
    !glassMode.enabled || glassMode.active
      ? 'Controls of liquid glass that bend the page behind them'
      : hardwareMode.active
        ? 'Shows once Hardware is off'
        : 'Off while your device asks for less transparency or more contrast'
  );
</script>

{#snippet hardwareCredit()}
  The look is <a
    href={SPEC01_URL}
    target="_blank"
    rel="noopener noreferrer"
    class="text-primary underline underline-offset-2"
  >
    SPEC-01
  </a> by Shu Ding (MIT), built on Vercel's UI SDK and set in IBM Plex Mono.
{/snippet}

{#snippet glassCredit()}
  The glass is <a
    href={LIQUID_GLASS_URL}
    target="_blank"
    rel="noopener noreferrer"
    class="text-primary underline underline-offset-2"
  >
    Liquid Glass UI
  </a> by Bilal Abdullah Gürşen (MIT). It needs WebGL2; without it, controls keep their usual look.
{/snippet}

{#snippet storageBar(heightClass: string)}
  <span
    class={cn(
      'bg-muted border-control-border flex w-full overflow-hidden rounded-full border',
      heightClass
    )}
    aria-hidden="true"
  >
    {#each storageSegments as segment (segment.key)}
      <span class="{segment.color} h-full" style:width="{segment.pct}%"></span>
    {/each}
  </span>
{/snippet}

{#snippet watchingFooter()}
  <!-- The folder paths as text, not a tooltip: a finger can't hover. -->
  <span class="block">{watching}</span>
  {#each folders as folder (folder.label)}
    <span class="block break-all">
      {folder.label}: <span class="text-caption-1 font-mono">{folder.path}</span>
    </span>
  {/each}
{/snippet}

{#snippet inboxCount()}
  {#if inboxPending > 0}
    <span
      class="bg-warning/15 text-warning-text text-caption-1 rounded-full px-2 py-0.5 font-semibold tabular-nums"
    >
      {inboxPending > 99 ? '99+' : inboxPending.toLocaleString()}
    </span>
  {/if}
{/snippet}

{#if user}
  {#if presentation === 'sheet'}
    <div class="flex flex-col gap-7 pt-2">
      <!-- Who you are. Not a row: the Settings row below is where it leads. -->
      <GroupedList.Section>
        <div class="rr-block flex items-center gap-3.5 px-4 py-3">
          {@render avatar(name, user.email, 'size-14 text-title-3')}
          <div class="flex min-w-0 flex-col">
            <p class="text-title-3 truncate">{name}</p>
            {#if name !== user.email}
              <p class="text-subheadline text-muted-foreground truncate">{user.email}</p>
            {/if}
            {#if !admin}
              <p class="text-footnote text-muted-foreground">{roleLabel(user.role)}</p>
            {/if}
          </div>
        </div>
      </GroupedList.Section>

      <!-- Listening stats shortcut for all users -->
      <GroupedList.Section>
        <GroupedList.Row
          href="/listening"
          onclick={close}
          icon={AudioLines}
          label="Listening stats"
          chevron
        />
      </GroupedList.Section>

      {#if !admin}
        <GroupedList.Section>
          <GroupedList.Row
            href="/inbox?tab=review"
            onclick={close}
            icon={Inbox}
            label="Songs to review"
            trailing={inboxCount}
            chevron
          />
        </GroupedList.Section>
      {/if}

      {#if admin}
        <GroupedList.Section header="Server & Curation">
          <GroupedList.Row
            href="/inbox"
            onclick={close}
            icon={Inbox}
            label="Review Inbox"
            trailing={inboxCount}
            chevron
          />
          <GroupedList.Row
            href="/pipeline"
            onclick={close}
            icon={Workflow}
            label="Pipeline"
            sublabel={pipelineSublabel}
            chevron
          >
            {#snippet trailing()}
              {#if pipelineRunning}
                <span class="bg-primary mh-v2-pulse size-2 shrink-0 rounded-full" aria-hidden="true"
                ></span>
              {/if}
            {/snippet}
          </GroupedList.Row>
          {#if offersMusicSources()}
            <GroupedList.Row
              href="/add"
              onclick={close}
              icon={Download}
              label="Add & Sources"
              chevron
            />
          {/if}
          <GroupedList.Row
            href="/manage"
            onclick={close}
            icon={SlidersHorizontal}
            label="Manage"
            chevron
          />
        </GroupedList.Section>
      {/if}
      {#if showRequestsSection}
        <GroupedList.Section header="Requests">
          <GroupedList.Row
            href="/add"
            onclick={close}
            icon={Download}
            label="Add & Sources"
            chevron
          />
        </GroupedList.Section>
      {/if}

      <GroupedList.Section header="Accounts on this device">
        {#if accounts === null}
          {#if accountsError}
            <GroupedList.Row onclick={loadAccounts} label="Couldn’t load accounts">
              {#snippet trailing()}
                <span class="text-body text-primary">Try again</span>
              {/snippet}
            </GroupedList.Row>
            <span class="sr-only" role="alert" aria-live="off">Couldn’t load accounts.</span>
          {:else}
            <GroupedList.Row role="status" aria-live="off" label="Loading accounts…">
              {#snippet trailing()}
                <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
              {/snippet}
            </GroupedList.Row>
          {/if}
        {:else}
          {#each accounts as account (account.userId)}
            {@const accountName = account.displayName?.trim() || account.email}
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
                  <Check class="text-primary size-5" strokeWidth={2.5} aria-hidden="true" />
                  <span class="sr-only">Signed in</span>
                {:else if accountActions.switchingTo === account.userId}
                  <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
                  <span class="sr-only">Switching…</span>
                {/if}
              {/snippet}
            </GroupedList.Row>
          {/each}
        {/if}
        <GroupedList.Row onclick={addAccount} busy={accountActions.busy}>
          {#snippet leading()}
            <span aria-hidden="true" class="bg-muted grid size-8 place-items-center rounded-full">
              <Plus class="text-primary size-[18px]" strokeWidth={2.25} />
            </span>
          {/snippet}
          <span class="text-body text-primary">Add account</span>
        </GroupedList.Row>
      </GroupedList.Section>

      <!-- A segmented control is a control, not a cell: it sits straight on the sheet under its
           header rather than boxed in a card of its own. -->
      <div class="mx-4">
        <p class="text-footnote text-muted-foreground px-4 pb-1.5" aria-hidden="true">Appearance</p>
        <SegmentedControl
          items={appearanceItems}
          value={appearance}
          label="Appearance"
          role="radiogroup"
          onValueChange={(v) => setMode(v)}
        />
      </div>

      <GroupedList.Section footer={glassCredit}>
        <SwitchRow
          label="Liquid Glass"
          sublabel={glassSublabel}
          checked={glassMode.enabled}
          onCheckedChange={(v) => glassMode.setEnabled(v)}
        />
      </GroupedList.Section>

      <!-- The hardware skin: an easter egg, so the switch exists only once someone has found it
           (the Konami code, or "spec-01" in search). The credit is the kit's author's. -->
      {#if hardwareMode.unlocked}
        <GroupedList.Section footer={hardwareCredit}>
          <SwitchRow
            label="Hardware"
            sublabel="Dress the app as a pocket instrument"
            checked={hardwareMode.enabled}
            onCheckedChange={(v) => hardwareMode.setEnabled(v)}
          />
          {#if hardwareMode.enabled && hardwareMode.soundsAvailable}
            <SwitchRow
              label="Key sounds"
              checked={hardwareMode.sounds}
              onCheckedChange={(v) => hardwareMode.setSounds(v)}
            />
          {/if}
        </GroupedList.Section>
      {/if}

      <GroupedList.Section footer={admin && folders.length ? watchingFooter : undefined}>
        <GroupedList.Row
          href="/settings"
          onclick={close}
          icon={Settings}
          label="Settings"
          chevron
        />
        {#if serverChangeable}
          <GroupedList.Row
            onclick={onchangeserver}
            icon={Server}
            label="Change server"
            sublabel={serverHost}
            chevron
          />
        {/if}
        {#if looping.active}
          <GroupedList.Row onclick={reportProblem} icon={Bug} label="Report a problem" />
        {/if}
        {#if admin}
          <GroupedList.Row
            onclick={onstorage}
            icon={HardDrive}
            label="Storage"
            sublabel={storageLabel || undefined}
            chevron
            aria-label={storageLabel
              ? `Storage, ${storageLabel}. Show breakdown`
              : 'Storage breakdown'}
          >
            <!-- The bar under the figure, the full width of the text column (iPhone Storage). -->
            {#if storageSegments.length}
              <span class="mt-1.5 mb-0.5 block">{@render storageBar('h-1.5')}</span>
            {/if}
          </GroupedList.Row>
        {/if}
      </GroupedList.Section>

      <div class="flex flex-col gap-1">
        <GroupedList.Section>
          <GroupedList.Row
            onclick={signOut}
            label="Sign out"
            destructive
            busy={accountActions.busy}
          >
            {#snippet trailing()}
              {#if accountActions.signingOut}
                <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
                <span class="sr-only">Signing out…</span>
              {/if}
            {/snippet}
          </GroupedList.Row>
        </GroupedList.Section>
        {@render versionLine()}
      </div>
    </div>
  {:else}
    <!-- Desktop menu. Same content, menu idiom: items for the actions, headings for the groups. -->
    <div class="rr-block flex items-center gap-3 px-2 py-2">
      {@render avatar(name, user.email, 'size-10 text-sm')}
      <div class="flex min-w-0 flex-col">
        <span class="truncate text-sm font-semibold">{name}</span>
        {#if name !== user.email}
          <span class="text-muted-foreground truncate text-xs">{user.email}</span>
        {/if}
        {#if !admin}
          <span class="text-muted-foreground text-xs">{roleLabel(user.role)}</span>
        {/if}
      </div>
    </div>

    <DropdownMenu.Separator />
    <DropdownMenu.Group>
      <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
        Accounts on this device
      </DropdownMenu.GroupHeading>
      {#if accounts === null}
        {#if accountsError}
          <span class="sr-only" role="alert" aria-live="off">Couldn’t load accounts.</span>
          <DropdownMenu.Item closeOnSelect={false} onSelect={loadAccounts} class="text-xs">
            Couldn’t load accounts — try again
          </DropdownMenu.Item>
        {:else}
          <div
            role="status"
            aria-live="off"
            class="text-muted-foreground flex items-center gap-2 px-2 py-1.5 text-xs"
          >
            <Loader2 class="size-3.5 animate-spin" aria-hidden="true" /> Loading accounts…
          </div>
        {/if}
      {:else}
        {#each accounts as account (account.userId)}
          {@const accountName = account.displayName?.trim() || account.email}
          <!-- closeOnSelect off: the spinner has to stay visible until the reload lands. -->
          <DropdownMenu.Item
            closeOnSelect={false}
            onSelect={() => handleSwitch(account)}
            disabled={accountActions.busy && accountActions.switchingTo !== account.userId}
            aria-disabled={accountActions.switchingTo === account.userId ? 'true' : undefined}
            aria-busy={accountActions.switchingTo === account.userId ? 'true' : undefined}
            class="rr-block gap-2.5"
          >
            {@render avatar(accountName, account.email, 'size-7 text-nav-xs')}
            <span class="flex min-w-0 flex-1 flex-col">
              <span class="text-nav truncate font-medium">{accountName}</span>
              <span class="text-muted-foreground text-nav-xs truncate">
                {accountSubtitle(account)}
              </span>
            </span>
            {#if account.isActive}
              <Check class="text-primary size-4" aria-hidden="true" />
              <span class="sr-only">Signed in</span>
            {:else if accountActions.switchingTo === account.userId}
              <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
              <span class="sr-only">Switching…</span>
            {/if}
          </DropdownMenu.Item>
        {/each}
      {/if}
      <DropdownMenu.Item onSelect={addAccount} disabled={accountActions.busy}>
        <UserPlus /> Add account
      </DropdownMenu.Item>
    </DropdownMenu.Group>

    <DropdownMenu.Separator />
    <!-- Appearance as a segmented control that is still a menu: three radio items laid out as
         segments, so arrow keys reach them and each announces as a checked option. A plain
         SegmentedControl can't live in a menu — Tab closes a menu, so its buttons would be
         unreachable from the keyboard. -->
    <DropdownMenuPrimitive.RadioGroup
      value={appearance}
      onValueChange={(v) => setMode(v as Appearance)}
      aria-label="Appearance"
      class="px-2 pt-1 pb-2"
    >
      <div class="text-muted-foreground pb-1.5 text-xs font-medium" aria-hidden="true">
        Appearance
      </div>
      <div class="bg-muted grid grid-cols-3 gap-0.5 rounded-[9px] p-0.5">
        {#each appearanceItems as item (item.value)}
          <DropdownMenuPrimitive.RadioItem
            value={item.value}
            closeOnSelect={false}
            class="data-highlighted:ring-ring data-[state=checked]:bg-segmented-thumb data-[state=checked]:border-segmented-thumb-border data-[state=checked]:text-foreground text-muted-foreground hover:text-foreground text-nav flex h-7 cursor-default items-center justify-center rounded-[7px] border border-transparent font-medium transition-colors select-none focus-visible:outline-hidden data-highlighted:ring-2 data-[state=checked]:shadow-[0_1px_2px_rgb(0_0_0/0.12),0_0_0_0.5px_rgb(0_0_0/0.04)] data-[state=checked]:forced-colors:border-2 data-[state=checked]:forced-colors:border-[CanvasText] pointer-coarse:h-9"
          >
            {item.label}
          </DropdownMenuPrimitive.RadioItem>
        {/each}
      </div>
    </DropdownMenuPrimitive.RadioGroup>
    <DropdownMenu.CheckboxItem
      checked={glassMode.enabled}
      closeOnSelect={false}
      onCheckedChange={(v) => glassMode.setEnabled(v)}
    >
      Liquid Glass
    </DropdownMenu.CheckboxItem>
    {#if hardwareMode.unlocked}
      <!-- The hardware skin's switches, once the egg is found (see the sheet above). -->
      <DropdownMenu.CheckboxItem
        checked={hardwareMode.enabled}
        closeOnSelect={false}
        onCheckedChange={(v) => hardwareMode.setEnabled(v)}
      >
        Hardware
      </DropdownMenu.CheckboxItem>
      {#if hardwareMode.enabled && hardwareMode.soundsAvailable}
        <DropdownMenu.CheckboxItem
          checked={hardwareMode.sounds}
          closeOnSelect={false}
          onCheckedChange={(v) => hardwareMode.setSounds(v)}
        >
          Key sounds
        </DropdownMenu.CheckboxItem>
      {/if}
      <!-- The credit, as in the sheet's footer: the design is Shu Ding's SPEC-01. -->
      <DropdownMenu.Item>
        {#snippet child({ props })}
          <a href={SPEC01_URL} target="_blank" rel="noopener noreferrer" {...props}>
            <ExternalLink /> SPEC-01 by Shu Ding
          </a>
        {/snippet}
      </DropdownMenu.Item>
    {/if}

    <DropdownMenu.Separator />
    <DropdownMenu.Item>
      {#snippet child({ props })}
        <a href="/listening" {...props}><AudioLines /> Listening stats</a>
      {/snippet}
    </DropdownMenu.Item>
    <DropdownMenu.Item>
      {#snippet child({ props })}
        <a href="/settings" {...props}><Settings /> Settings</a>
      {/snippet}
    </DropdownMenu.Item>
    {#if looping.active}
      <DropdownMenu.Item onSelect={reportProblem}>
        <Bug /> Report a problem
      </DropdownMenu.Item>
    {/if}
    {#if admin}
      <DropdownMenu.Item onSelect={onstorage} class="flex-col items-stretch gap-1.5 py-1.5">
        <span class="flex items-center gap-1.5">
          <HardDrive />
          <span class="flex-1">Storage</span>
          <span class="text-muted-foreground text-xs tabular-nums">{storageLabel}</span>
        </span>
        {#if storageSegments.length}
          {@render storageBar('h-1.5')}
        {/if}
      </DropdownMenu.Item>
      {#if folders.length && offersMusicSources()}
        <DropdownMenu.Item>
          {#snippet child({ props })}
            <a
              href="/settings?tab=sources"
              title={folders.map((f) => `${f.label}: ${f.path}`).join('\n')}
              {...props}
            >
              <FolderSync />
              {watching}
            </a>
          {/snippet}
        </DropdownMenu.Item>
      {/if}
    {/if}

    {#if serverChangeable}
      <DropdownMenu.Item onSelect={onchangeserver}>
        <Server /> Change server
      </DropdownMenu.Item>
    {/if}

    <DropdownMenu.Separator />
    <DropdownMenu.Item
      variant="destructive"
      closeOnSelect={false}
      disabled={accountActions.switchingTo !== null}
      aria-disabled={accountActions.busy ? 'true' : undefined}
      aria-busy={accountActions.signingOut ? 'true' : undefined}
      onSelect={signOut}
    >
      {#if accountActions.signingOut}
        <Loader2 class="animate-spin" aria-hidden="true" /> Signing out…
      {:else}
        <LogOut /> Sign out
      {/if}
    </DropdownMenu.Item>
    <DropdownMenu.Separator />
    {@render versionLine()}
  {/if}
{/if}

{#snippet versionLine()}
  {@const text = version ? `v${version}` : null}
  {#if admin && presentation === 'menu'}
    <DropdownMenu.Item class="text-muted-foreground text-nav-xs">
      {#snippet child({ props })}
        <a href="/settings?tab=updates" {...props}>
          MusicHoarder {#if text}<span class="text-primary">{text}</span>{/if}
          {hosting}
        </a>
      {/snippet}
    </DropdownMenu.Item>
  {:else if admin}
    <a
      href="/settings?tab=updates"
      onclick={close}
      class="text-footnote text-muted-foreground focus-visible:ring-ring mx-auto flex min-h-11 items-center justify-center rounded-lg px-3 focus-visible:ring-2 focus-visible:outline-hidden"
    >
      MusicHoarder{#if text}&nbsp;<span class="text-primary">
          {text}
        </span>{/if}{#if hosting}&nbsp;{hosting}{/if}
    </a>
  {:else}
    <p
      class={cn(
        'text-muted-foreground text-center',
        presentation === 'menu' ? 'text-nav-xs px-2 py-1.5' : 'text-footnote px-4 py-3'
      )}
    >
      MusicHoarder{text ? ` ${text}` : ''}
      {hosting}
    </p>
  {/if}
{/snippet}

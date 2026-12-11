<script lang="ts">
  import { tick } from 'svelte';
  import { poll } from '#lib/poll.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { beforeNavigate, goto, refreshAll } from '$app/navigation';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { page } from '$app/state';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import PurgeStatusBanner, {
    purgeAnnouncement
  } from '#lib/components/settings/PurgeStatusBanner.svelte';
  import MusicVideoAuditCard from '#lib/components/settings/MusicVideoAuditCard.svelte';
  import StagedSourceReleaseBanner, {
    releaseAnnouncement
  } from '#lib/components/settings/StagedSourceReleaseBanner.svelte';
  import DownloadsCard from '#lib/components/settings/DownloadsCard.svelte';
  import InstallAppCard from '#lib/components/settings/InstallAppCard.svelte';
  import PeopleCard from '#lib/components/settings/PeopleCard.svelte';
  import ProviderModulesPanel from '#lib/components/settings/ProviderModulesPanel.svelte';
  import { countEnabledProviders } from '#lib/components/settings/provider-order.ts';
  import YouTubeCookiesCard from '#lib/components/settings/YouTubeCookiesCard.svelte';
  import InstanceSettingsCard from '#lib/components/settings/InstanceSettingsCard.svelte';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { joinDescribedBy } from '#lib/components/settings/field-wiring.ts';
  import { featuresStore } from '#lib/stores/features.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { shortcutPrefs } from '#lib/stores/shortcut-prefs.svelte.ts';
  import { createOptimisticCommitter } from '#lib/components/settings/optimistic.ts';
  import { COPY_FAILED_MESSAGE, copyText } from '#lib/components/settings/copy-text.ts';
  import {
    resolveSettingsView,
    sectionHref,
    visibleSections,
    type SectionId
  } from '#lib/components/settings/sections.ts';
  import {
    defaultPasskeyName,
    passkeyPlatform,
    passkeyUnlockPhrase,
    type PasskeyPlatform
  } from '#lib/components/settings/passkey-copy.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { avatar } from '#lib/components/v2/AccountPanel.svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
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
    fetchSpotifyCredentials,
    saveSpotifyCredentials,
    fetchSpotifyStatus,
    fetchSpotifyConnectUrl,
    disconnectSpotify,
    fetchSettings,
    fetchProviderModules,
    updateSettings,
    purgeAll,
    purgePostFingerprint,
    fetchPurgeStatus,
    fetchStagedSourcePreview,
    fetchStagedSourceStatus,
    startStagedSourceRelease,
    registerPasskey,
    listPasskeys,
    listAccounts,
    deletePasskey,
    syncPasskeysWithPasswordManager,
    updateDisplayName,
    sendTestPush,
    sync,
    soulseek,
    type AccountView,
    type PasskeyView,
    type SyncStatus,
    type SoulseekStatus,
    type PurgeMode,
    type PurgeSnapshot,
    type StagedSourceReleasePreview,
    type StagedSourceReleaseSnapshot,
    type SettingsResponse,
    type ProviderCategoryDto,
    type ProviderModuleDto,
    type SpotifyCredentialsResponse,
    type SpotifyStatusResponse
  } from '#lib/api-client.ts';
  import { accountActions } from '#lib/auth/account-actions.svelte.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { isAdmin, isDemo, roleLabel } from '#lib/auth/capabilities.ts';
  import { formatDate, formatFileSize } from '#lib/formatters.ts';
  import { toast } from 'svelte-sonner';
  import {
    BellOff,
    Check,
    CircleArrowUp,
    CircleCheck,
    Copy,
    FlaskConical,
    FolderInput,
    FolderOutput,
    KeyRound,
    Loader2,
    Plus,
    Radar,
    Share,
    Trash2,
    TrendingUp,
    Users
  } from '@lucide/svelte';

  const formatBytes = (bytes: number) => (bytes > 0 ? formatFileSize(bytes) : '0 B');

  // ── sections ─────────────────────────────────────────────────────────────────
  // Which section shows is a pure function of the URL (sections.ts): on a phone a section is a
  // page pushed over the Settings root — a row tap is a real navigation to ?tab=X, so the nav
  // bar's Back takes it away again — and on a desktop the pane list beside it rewrites ?tab= in
  // place. Nothing about the section lives in component state, so Back, a reload and every deep
  // link (?tab=people|sources|account|updates) land in the same place.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  const user = $derived(page.data.user);
  const admin = $derived(isAdmin(user));
  const demo = $derived(isDemo(user));
  const version = $derived(
    appVersionStore.current ?? (page.data.appVersion as string | null | undefined) ?? null
  );

  const visible = $derived(visibleSections(user));
  // Two panes need room for both. Below this width the section column would be narrower than a
  // phone's (768–1023px with the app sidebar open left it about 330px), so the page stacks
  // instead — the root list, each section pushed over it — as iPadOS Settings does in a narrow
  // window. Measured on the page itself, so a collapsed app sidebar gets the panes back.
  // (Before the first measurement the breakpoint decides; it lands before the first paint.)
  const PANES_MIN_WIDTH = 720;
  let pageWidth = $state(0);
  const stacked = $derived(compact || (pageWidth > 0 && pageWidth < PANES_MIN_WIDTH));
  const view = $derived(resolveSettingsView(page.url, user, stacked));
  const section = $derived(view.section);
  // One person's page under People (?tab=people&person=<id>), pushed over the People list.
  const person = $derived(view.person);
  let personTitle = $state<string | null>(null);
  const canSee = (id: SectionId) => visible.some((s) => s.id === id);
  const labelOf = (id: SectionId) => visible.find((s) => s.id === id)?.label ?? 'Settings';

  // A URL naming a section this person cannot see is corrected in place (a replace, so Back
  // does not return to it): to the root on a phone, the first section on a desktop.
  $effect(() => {
    const target = view.redirect;
    if (target) void replaceUrl(target, { reset: true });
  });

  // A member has one section, so the desktop gets no pane list for them (a list of one row is
  // not navigation) — and the page keeps the name they reached it by.
  const showPaneList = $derived(!stacked && visible.length > 1);
  const barTitle = $derived(
    person
      ? (personTitle ?? 'Person')
      : visible.length === 1 || section === null
        ? 'Settings'
        : labelOf(section)
  );
  // A person's page names its list at every width (a desktop bar otherwise has no Back, and a
  // phone that deep-linked here would go back to the Settings root, skipping People). A stacked
  // desktop section names the root it was pushed from: a desktop bar has no Back of its own.
  const barBack = $derived(
    person
      ? { label: 'People', href: sectionHref('people') }
      : !compact && stacked && section !== null && visible.length > 1
        ? { label: 'Settings', href: '/settings' }
        : undefined
  );
  // A section or a person names its page, so "Back to Playback" (not "Back to Settings") leads
  // back from anything pushed from it, and the browser-tab title the route announcer reads says
  // where this is. The root and a member's single section keep the nav's own "Settings", and a
  // person waits for their name. titleOf is read first so the effect runs again once the
  // navigation is recorded — until then the entry does not exist and setTitle has nothing to patch.
  const ownTitle = $derived(
    person ? personTitle : section !== null && visible.length > 1 ? labelOf(section) : null
  );
  $effect(() => {
    if (ownTitle && tabMemory.titleOf(page.url) !== ownTitle)
      tabMemory.setTitle(page.url, ownTitle);
  });

  // Account opens on its own header (avatar, name, email), which is the page's visual title, so
  // the bar keeps an inline title rather than stacking a large one above it — as iOS does for
  // the Apple Account page. A person's page is titled by a name or an email, which a large title
  // would wrap or cut.
  const largeTitle = $derived(section !== 'account' && !person);

  // Desktop pane list: a selection replaces the URL rather than pushing, like picking a pane
  // in System Settings. Modified clicks still open the link in a new tab.
  function selectPane(event: MouseEvent, id: SectionId) {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) {
      return;
    }
    event.preventDefault();
    // Compared by URL, not by section: from a person's page, People's own row goes back to the
    // People list.
    const target = sectionHref(id);
    if (page.url.pathname + page.url.search !== target) void replaceUrl(target);
  }

  // ── instance settings drafts & leave guard ─────────────────────────────────────
  // Lazy-mount InstanceSettingsCard the first time an admin opens Keys and integrations so
  // non-admin and demo accounts never fetch instance settings, then keep it mounted in a hidden
  // container so pane switches preserve unsaved drafts and staged removals in memory.
  let instanceMounted = $state(false);
  let instanceDirty = $state(false);
  let instanceCard = $state<{ discardAll: () => void } | null>(null);
  let instanceScrollViewport = $state<HTMLElement | null>(null);
  let leaveDialogOpen = $state(false);
  let pendingLeaveHref = $state<string | null>(null);
  let bypassLeaveGuard = false;
  let wasInstanceSection = false;

  $effect(() => {
    if (section === 'instance' && canSee('instance')) instanceMounted = true;
  });

  $effect(() => {
    const isInstance = section === 'instance';
    if (isInstance && !wasInstanceSection && instanceScrollViewport) {
      instanceScrollViewport.scrollTop = 0;
    }
    wasInstanceSection = isInstance;
  });

  function handleBeforeUnload(event: BeforeUnloadEvent) {
    if (!instanceDirty) return;
    event.preventDefault();
    event.returnValue = '';
  }

  beforeNavigate((navigation) => {
    if (!instanceDirty || bypassLeaveGuard) return;
    if (navigation.willUnload) {
      navigation.cancel();
      return;
    }
    const toUrl = navigation.to?.url;
    if (!toUrl || toUrl.pathname === page.url.pathname) return;
    navigation.cancel();
    pendingLeaveHref = `${toUrl.pathname}${toUrl.search}${toUrl.hash}`;
    leaveDialogOpen = true;
  });

  function cancelLeave() {
    leaveDialogOpen = false;
    pendingLeaveHref = null;
  }

  function confirmLeave() {
    const target = pendingLeaveHref;
    leaveDialogOpen = false;
    pendingLeaveHref = null;
    instanceCard?.discardAll();
    instanceDirty = false;
    if (!target) return;
    bypassLeaveGuard = true;
    void goto(target).finally(() => {
      bypassLeaveGuard = false;
    });
  }

  // The selected pane is marked the way the app sidebar beside it marks the current page — a grey
  // fill with the label and icon in the tint — so the window shows one selection style, not two.
  // The fill is a step stronger than the sidebar's (--secondary, not --sidebar-accent): on a white
  // card GroupedList's own `selected` grey all but vanishes (about 1.13:1 in light). No hairline
  // runs through or against the selected row.
  const PANE_ROW = '[&:has(+[data-selected])]:after:hidden';
  const PANE_SELECTED =
    'bg-secondary hover:bg-secondary active:bg-secondary after:hidden [&_.text-foreground]:text-primary [&_.text-foreground]:font-medium';
  const PANE_TILE_SELECTED = 'text-primary';

  // ── account ────────────────────────────────────────────────────────────────────
  const displayName = $derived(user ? user.displayName?.trim() || user.email : '');

  async function handleSignOut(allSessions = false) {
    await accountActions.signOutWithFeedback(allSessions);
  }
  let signOutEverywhereOpen = $state(false);

  // ── accounts on this browser (account switcher) ────────────────────────────────
  let browserAccounts = $state<AccountView[] | null>(null);
  let accountsFailed = $state(false);
  // Not reactive on purpose: it only guards against a second request while one is in flight.
  let accountsInFlight = false;

  function loadBrowserAccounts() {
    if (accountsInFlight) return;
    accountsInFlight = true;
    void (async () => {
      try {
        browserAccounts = await listAccounts();
      } catch {
        accountsFailed = true;
      } finally {
        accountsInFlight = false;
      }
    })();
  }

  // Fetched lazily, the first time the Account section shows — and again after "Try again",
  // which only clears the failure so this is the one place a fetch starts.
  $effect(() => {
    if (section !== 'account' || browserAccounts !== null || accountsFailed) return;
    loadBrowserAccounts();
  });

  async function handleSwitchAccount(account: AccountView) {
    if (account.isActive) return;
    await accountActions.switchAccountWithFeedback(account.userId);
  }

  // ── account name (admin-only; demo/member writes are rejected server-side) ─────
  let isEditingName = $state(false);
  let nameDraft = $state('');
  let isSavingName = $state(false);
  let nameError = $state<string | null>(null);
  let nameRowRef = $state<HTMLElement | null>(null);

  function startEditName() {
    nameDraft = user?.displayName ?? '';
    nameError = null;
    isEditingName = true;
  }

  function closeEditName() {
    isEditingName = false;
    void tick().then(() => nameRowRef?.focus());
  }

  async function handleSaveName() {
    if (isSavingName) return;
    isSavingName = true;
    nameError = null;
    try {
      await updateDisplayName(nameDraft.trim() || null);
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
  let pushStatus = $state<PushState | null>(null);
  let pushWorking = $state(false);
  let pushTesting = $state(false);

  $effect(() => {
    if (section !== 'account' || !user || demo) return;
    let cancelled = false;
    void pushState(user.id).then((s) => {
      if (!cancelled) pushStatus = s;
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
  let passkeys = $state<PasskeyView[]>([]);
  let passkeysLoading = $state(false);
  let newPasskeyName = $state('');
  let isAddingPasskey = $state(false);
  let passkeyError = $state<string | null>(null);
  // The passkey whose Remove confirm is open: one confirm per row, so the rows share this id.
  let removingPasskeyId = $state<string | null>(null);

  const canUsePasskeys = $derived(!demo);

  $effect(() => {
    passkeySupported = isPasskeySupported();
    platform = passkeyPlatform(navigator.userAgent ?? '', navigator.maxTouchPoints ?? 0);
  });

  $effect(() => {
    if (!canUsePasskeys) return;
    let cancelled = false;
    void (async () => {
      passkeysLoading = true;
      try {
        const list = await listPasskeys();
        if (!cancelled) passkeys = list;
        // Opening the list is when a password manager can catch up with passkeys removed
        // elsewhere (another browser, the phone).
        if (!cancelled) void syncPasskeysWithPasswordManager();
      } catch {
        // non-fatal; the section just shows none
      } finally {
        if (!cancelled) passkeysLoading = false;
      }
    })();
    return () => {
      cancelled = true;
    };
  });

  async function handleAddPasskey() {
    isAddingPasskey = true;
    passkeyError = null;
    try {
      // Left empty, the passkey is named after the device it was made on ("iPhone"), which is
      // what the list needs to tell two of them apart later.
      const created = await registerPasskey(newPasskeyName.trim() || defaultPasskeyName(platform));
      passkeys = [created, ...passkeys];
      newPasskeyName = '';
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
      // Otherwise the password manager keeps offering a passkey that can no longer sign in.
      void syncPasskeysWithPasswordManager();
      // The row just vanishes otherwise — say it was the removal, not a glitch.
      toast.success('Passkey removed');
    } catch (err) {
      passkeyError = err instanceof Error ? err.message : 'Could not remove passkey.';
    }
  }

  // ── soulseek & sync status (admin-only, read-only) ────────────────────────────
  let soulseekStatus = $state<SoulseekStatus | null>(null);
  let syncStatus = $state<SyncStatus | null>(null);
  let soulseekSyncLoaded = $state(false);

  $effect(() => {
    if (!admin) return;
    let cancelled = false;
    void (async () => {
      const [slsk, syncResp] = await Promise.all([
        soulseek.getStatus().catch(() => null),
        sync.getStatus().catch(() => null)
      ]);
      if (cancelled) return;
      soulseekStatus = slsk;
      syncStatus = syncResp;
      soulseekSyncLoaded = true;
    })();
    return () => {
      cancelled = true;
    };
  });

  const soulseekValue = $derived.by(() => {
    if (!soulseekSyncLoaded) return 'Loading…';
    if (!soulseekStatus) return 'Unavailable';
    if (!soulseekStatus.configured) return 'Not configured';
    return soulseekStatus.connected ? 'Connected' : 'Disconnected';
  });
  const syncValue = $derived.by(() => {
    if (!soulseekSyncLoaded) return 'Loading…';
    return syncStatus ? syncStatus.mode : 'Unavailable';
  });

  // ── settings + spotify state ───────────────────────────────────────────────────
  let isLoading = $state(true);
  let settings = $state<SettingsResponse | null>(null);
  // The settings document could not be read: Sources, Providers and Library output say so (with
  // a retry) rather than showing "Not set" paths and switches that are disabled for no reason.
  let settingsFailed = $state(false);
  let loadAttempt = $state(0);
  let providerCategories = $state<ProviderCategoryDto[] | null>(null);
  let providersFailed = $state(false);

  // Spotify credential form state
  let clientId = $state('');
  let clientSecret = $state('');
  let isSaving = $state(false);
  let showSecret = $state(false);
  let savedCredentials = $state<SpotifyCredentialsResponse | null>(null);
  let spotifyStatus = $state<SpotifyStatusResponse | null>(null);
  let saveResult = $state<{ success: boolean; message: string } | null>(null);
  let isConnecting = $state(false);
  let spotifyError = $state<string | null>(null);
  let disconnectOpen = $state(false);
  let redirectCopied = $state(false);

  // Purge state
  let purgeSnapshot = $state<PurgeSnapshot | null>(null);
  let purgeStartError = $state<string | null>(null);
  // The start request is out: both rows stay unavailable until it answers, so a second tap
  // cannot send a second purge.
  let purgeStarting = $state(false);
  const purgeRunning = $derived(purgeSnapshot?.status === 'running');
  let resetDialogOpen = $state(false);

  // Staged-source release: downloads are copied into the library; once verified, the staged copy is
  // dead weight. Toggle = hourly sweep; "Release now" = one immediate run with progress.
  let stagedPreview = $state<StagedSourceReleasePreview | null>(null);
  let stagedSnapshot = $state<StagedSourceReleaseSnapshot | null>(null);
  let stagedToggleBusy = $state(false);
  let stagedToggleError = $state<string | null>(null);
  let stagedStartError = $state<string | null>(null);
  let releaseDialogOpen = $state(false);
  let releaseStarting = $state(false);
  const stagedRunning = $derived(stagedSnapshot?.status === 'running');
  const releaseDisabled = $derived(
    stagedRunning ||
      releaseStarting ||
      purgeRunning ||
      !stagedPreview ||
      !!stagedPreview.unavailableReason ||
      stagedPreview.eligible === 0
  );

  async function refreshStagedPreview() {
    try {
      stagedPreview = await fetchStagedSourcePreview();
    } catch {
      // leave the last preview in place
    }
  }

  async function onToggleReleaseStagedSources(next: boolean) {
    if (!settings) return;
    stagedToggleBusy = true;
    stagedToggleError = null;
    const setReleaseStaged = (value: boolean) => {
      if (settings) {
        settings = {
          ...settings,
          downloads: { ...settings.downloads, releaseStagedSources: value }
        };
      }
    };
    const err = await commitSetting('releaseStagedSources', {
      read: () => settings?.downloads.releaseStagedSources ?? false,
      write: setReleaseStaged,
      next,
      save: async () => {
        await inOrder(() => updateSettings({ downloads: { releaseStagedSources: next } }));
      }
    });
    if (err) {
      stagedToggleError = err instanceof Error ? err.message : 'Could not change that setting.';
    }
    stagedToggleBusy = false;
  }

  async function handleReleaseStagedSources() {
    if (releaseStarting) return;
    stagedStartError = null;
    releaseStarting = true;
    const response = await startStagedSourceRelease()
      .catch(() => ({ ok: false as const, message: 'Couldn’t reach the server. Try again.' }))
      .finally(() => (releaseStarting = false));
    if (!response.ok) {
      stagedStartError = response.message;
      return;
    }
    stagedSnapshot = {
      status: 'running',
      mode: 'manual',
      jobId: response.jobId,
      startedAt: new Date().toISOString(),
      completedAt: null,
      candidates: 0,
      released: 0,
      alreadyMissing: 0,
      skippedVerification: 0,
      raced: 0,
      failed: 0,
      bytesReclaimed: 0,
      error: null
    };
  }

  // "Purge all data" is the most destructive action in the app — it requires an explicit typed
  // acknowledgment (not just a click-through Cancel/Confirm) before the dialog's action enables.
  let purgeAllDialogOpen = $state(false);
  let purgeAllConfirmText = $state('');
  const PURGE_ALL_CONFIRM_WORD = 'DELETE';
  const purgeAllConfirmed = $derived(
    purgeAllConfirmText.trim().toUpperCase() === PURGE_ALL_CONFIRM_WORD
  );
  function onPurgeAllDialogOpenChange(open: boolean) {
    purgeAllDialogOpen = open;
    if (!open) purgeAllConfirmText = '';
  }

  const redirectUri = $derived(
    settings?.spotify.oAuthRedirectBaseUrl
      ? `${settings.spotify.oAuthRedirectBaseUrl.replace(/\/$/, '')}/api/spotify/callback`
      : 'http://127.0.0.1:5142/api/spotify/callback'
  );

  $effect(() => {
    // Spotify creds, purge state, and the settings document are all instance configuration —
    // a member's Settings is just their own account, so skip the fetches (the demo's would be
    // refused; its sections say so rather than showing blanks). Runs again on "Try again".
    void loadAttempt;
    if (!admin) {
      isLoading = false;
      return;
    }
    let cancelled = false;
    void (async () => {
      isLoading = true;
      try {
        const [creds, status, purge, settingsResp, staged, providerCatalog] = await Promise.all([
          fetchSpotifyCredentials().catch(
            () => ({ clientId: null, hasClientSecret: false }) as SpotifyCredentialsResponse
          ),
          fetchSpotifyStatus().catch(
            () =>
              ({
                connected: false,
                hasCredentials: false,
                tokenExpired: false,
                canSaveLikes: false
              }) as SpotifyStatusResponse
          ),
          fetchPurgeStatus().catch(() => null),
          fetchSettings().catch(() => null),
          fetchStagedSourceStatus().catch(() => null),
          fetchProviderModules().catch(() => null)
        ]);
        if (cancelled) return;
        savedCredentials = creds;
        spotifyStatus = status;
        if (creds.clientId) clientId = creds.clientId;
        if (purge) purgeSnapshot = purge;
        if (staged) stagedSnapshot = staged;
        settingsFailed = settingsResp === null;
        providersFailed = providerCatalog === null;
        if (providerCatalog) {
          providerCategories = providerCatalog.categories;
        }
        if (settingsResp) {
          settings = settingsResp;
          if (settingsResp.downloads.enabled) void refreshStagedPreview();
        }
      } finally {
        if (!cancelled) isLoading = false;
      }
    })();
    return () => {
      cancelled = true;
    };
  });

  // Poll purge status while running
  $effect(() => {
    if (purgeSnapshot?.status !== 'running') return;
    let cancelled = false;
    const tick = async () => {
      try {
        const snap = await fetchPurgeStatus();
        if (!cancelled) purgeSnapshot = snap;
      } catch {
        // keep polling on transient errors
      }
    };
    const stop = poll(tick, 1500);
    return () => {
      cancelled = true;
      stop();
    };
  });

  // Poll the staged-source release while running; refresh the preview once it settles.
  $effect(() => {
    if (stagedSnapshot?.status !== 'running') return;
    let cancelled = false;
    const tick = async () => {
      try {
        const snap = await fetchStagedSourceStatus();
        if (cancelled) return;
        stagedSnapshot = snap;
        if (snap.status !== 'running') void refreshStagedPreview();
      } catch {
        // keep polling on transient errors
      }
    };
    const stop = poll(tick, 1500);
    return () => {
      cancelled = true;
      stop();
    };
  });

  async function handlePurge(mode: PurgeMode) {
    if (purgeStarting) return;
    purgeStartError = null;
    purgeStarting = true;
    const response = await (mode === 'post-fingerprint' ? purgePostFingerprint() : purgeAll())
      .catch(() => ({ ok: false as const, message: 'Couldn’t reach the server. Try again.' }))
      .finally(() => (purgeStarting = false));
    if (!response.ok) {
      purgeStartError = response.message;
      return;
    }
    purgeSnapshot = {
      status: 'running',
      mode,
      jobId: response.jobId,
      startedAt: new Date().toISOString(),
      completedAt: null,
      songsTotal: 0,
      songsProcessed: 0,
      filesTotal: 0,
      filesDeleted: 0,
      filesFailed: 0,
      spotifyMatchesCleared: 0,
      error: null
    };
  }

  async function handleSaveCredentials() {
    if (!clientId.trim() || !clientSecret.trim()) {
      saveResult = { success: false, message: 'Both Client ID and Client Secret are required.' };
      return;
    }
    isSaving = true;
    saveResult = null;
    try {
      await saveSpotifyCredentials(clientId.trim(), clientSecret.trim());
      saveResult = { success: true, message: 'Spotify credentials saved.' };
      savedCredentials = { clientId: clientId.trim(), hasClientSecret: true };
      clientSecret = '';
      void refreshProviderModules();
    } catch (err) {
      saveResult = {
        success: false,
        message: err instanceof Error ? err.message : 'Failed to save credentials.'
      };
    } finally {
      isSaving = false;
    }
  }

  async function handleConnectSpotify() {
    isConnecting = true;
    spotifyError = null;
    try {
      const { authorizationUrl } = await fetchSpotifyConnectUrl();
      window.location.href = authorizationUrl;
    } catch (err) {
      spotifyError = err instanceof Error ? err.message : 'Could not start the Spotify connection.';
      isConnecting = false;
    }
  }

  async function handleDisconnectSpotify() {
    spotifyError = null;
    try {
      await disconnectSpotify();
      spotifyStatus = spotifyStatus
        ? { ...spotifyStatus, connected: false, connectedAt: null }
        : spotifyStatus;
    } catch (err) {
      spotifyError = err instanceof Error ? err.message : 'Could not disconnect Spotify.';
    }
  }

  const spotifyValue = $derived(
    spotifyStatus?.connected
      ? 'Connected'
      : savedCredentials?.hasClientSecret
        ? 'Credentials set'
        : demo
          ? 'Hidden in the demo'
          : 'Not configured'
  );

  // ── switches apply as they are flipped ─────────────────────────────────────────
  // Every switch in Settings commits on change, iOS-style: providers and AI grading used to flip
  // locally and wait for a separate Save button, while the staging and People switches applied at
  // once — so a phone user who flipped a provider and navigated away lost the change silently.
  // The switch moves at once (applyOptimistically); a spinner shows while the write is in flight;
  // a refusal puts it back and says why under the section. Writes are chained so two quick flips
  // land in the order they were made.
  let writeQueue: Promise<unknown> = Promise.resolve();
  function inOrder(write: () => Promise<unknown>): Promise<unknown> {
    const run = writeQueue.then(write, write);
    writeQueue = run.catch(() => {});
    return run;
  }
  // Remembers what the server last confirmed per switch, so two quick flips that both fail end
  // on the server's value rather than the first flip's (optimistic.ts).
  const commitSetting = createOptimisticCommitter<boolean>();

  async function refreshProviderModules() {
    try {
      const catalog = await fetchProviderModules();
      providerCategories = catalog.categories;
      providersFailed = false;
    } catch {
      // Leave existing provider state in place on transient error.
    }
  }

  function syncSettingsForModule(mod: ProviderModuleDto) {
    featuresStore.syncFromProviderModule(mod.id, mod.enabled, mod.ready);
    if (!settings) return;
    const enrichmentKeys = {
      'enrichment:acoustid': 'acoustId',
      'enrichment:musicbrainz': 'musicBrainzWeb',
      'enrichment:spotify': 'spotifyApi',
      'enrichment:tracker': 'tracker',
      'enrichment:deezer': 'deezer',
      'enrichment:apple-music': 'appleMusic'
    } as const;
    for (const [id, key] of Object.entries(enrichmentKeys)) {
      if (mod.id === id) {
        settings = { ...settings, providers: { ...settings.providers, [key]: mod.enabled } };
        return;
      }
    }
    if (mod.id === 'lyrics:ai-transcription') {
      settings = {
        ...settings,
        lyricsTranscription: {
          ...settings.lyricsTranscription,
          enabled: mod.enabled && mod.ready
        }
      };
    } else if (mod.id === 'lyrics:ai-translation') {
      settings = {
        ...settings,
        lyricsTranslation: { enabled: mod.enabled && mod.ready }
      };
    } else if (mod.id === 'ai-grading:chat') {
      settings = {
        ...settings,
        qualityGrading: { ...settings.qualityGrading, enabled: mod.enabled }
      };
    }
  }

  let autoSyncSaving = $state(0);
  let autoSyncError = $state<string | null>(null);

  async function toggleAutoSync(value: boolean) {
    if (!settings) return;
    autoSyncError = null;
    autoSyncSaving += 1;
    const err = await commitSetting('lyricsAutoSync', {
      read: () => settings?.lyricsTranscription.autoSync ?? false,
      write: (v) => {
        if (settings) {
          settings = {
            ...settings,
            lyricsTranscription: {
              ...settings.lyricsTranscription,
              autoSync: v,
              autoSyncChosen: true
            }
          };
        }
      },
      next: value,
      save: async () => {
        await inOrder(() => updateSettings({ lyricsTranscription: { autoSync: value } }));
      }
    });
    if (err) {
      autoSyncError = err instanceof Error ? err.message : 'Failed to save the AI lyrics setting.';
    }
    autoSyncSaving -= 1;
  }

  let videoAutoSaving = $state(0);
  let videoAutoError = $state<string | null>(null);

  async function toggleAutoDownloadVideos(value: boolean) {
    if (!settings) return;
    videoAutoError = null;
    videoAutoSaving += 1;
    const err = await commitSetting('autoDownloadMusicVideos', {
      read: () => settings?.downloads.autoDownloadMusicVideos ?? false,
      write: (v) => {
        if (settings) {
          settings = {
            ...settings,
            downloads: { ...settings.downloads, autoDownloadMusicVideos: v }
          };
        }
      },
      next: value,
      save: async () => {
        await inOrder(() => updateSettings({ downloads: { autoDownloadMusicVideos: value } }));
      }
    });
    if (err) {
      videoAutoError =
        err instanceof Error ? err.message : 'Failed to save the music video setting.';
    }
    videoAutoSaving -= 1;
  }

  // A failed copy says so (plain-http LAN hosts have no async clipboard); the text is selectable.
  async function copyRedirectUri() {
    if (!(await copyText(redirectUri))) {
      toast.error(COPY_FAILED_MESSAGE);
      liveAnnouncer.announce(COPY_FAILED_MESSAGE, {
        politeness: 'assertive',
        channel: 'settings-copy'
      });
      return;
    }
    redirectCopied = true;
    liveAnnouncer.announce('Redirect URI copied.', {
      politeness: 'polite',
      channel: 'settings-copy'
    });
    setTimeout(() => (redirectCopied = false), 2000);
  }

  // ── updates ──────────────────────────────────────────────────────────────────
  const UPDATE_CMD = 'docker compose pull && docker compose up -d';
  let updateCmdCopied = $state(false);

  async function copyUpdateCommand() {
    if (!(await copyText(UPDATE_CMD))) {
      toast.error(COPY_FAILED_MESSAGE);
      liveAnnouncer.announce(COPY_FAILED_MESSAGE, {
        politeness: 'assertive',
        channel: 'settings-copy'
      });
      return;
    }
    updateCmdCopied = true;
    liveAnnouncer.announce('Update command copied.', {
      politeness: 'polite',
      channel: 'settings-copy'
    });
    setTimeout(() => (updateCmdCopied = false), 2000);
  }

  // The trailing value on the Providers row of the list: how many runtime modules are enabled.
  const providersValue = $derived.by(() => {
    if (!providerCategories) return undefined;
    const { enabled, total } = countEnabledProviders(providerCategories);
    return total > 0 ? `${enabled} of ${total}` : undefined;
  });

  // A disclosure's summary line in a section footer: the 18px footnote line plus py-2 is 34px,
  // so a pseudo-element grows the hit area to 44pt without spacing the footer out.
  const SUMMARY =
    'text-primary relative w-fit cursor-pointer py-2 select-none after:absolute after:inset-x-0 after:-inset-y-[5px]';
  // A link inside running footer text: the type stays put and the hit area grows to 44pt.
  const INLINE_LINK =
    'text-primary relative underline-offset-2 hover:underline after:absolute after:-inset-x-1 after:-inset-y-3.5';

  // A read-only server path, or why there is none to show. The demo cannot read the settings
  // document (it is admin-only), so it says so instead of rendering an empty field.
  function pathText(value: string | null | undefined): string {
    if (value) return value;
    if (demo) return 'Hidden in the demo';
    if (settingsFailed) return 'Unavailable';
    return isLoading ? 'Loading…' : 'Not set';
  }

  // ── progress announcements ─────────────────────────────────────────────────────
  // Only changes seen on this visit are spoken — a purge that finished last week, loaded with the
  // page, is not news. Routed through the root LiveAnnouncer so section switches never recreate it.
  let purgeSeen: string | null = null;
  let stagedSeen: string | null = null;

  $effect(() => {
    const snapshot = purgeSnapshot;
    if (isLoading) return;
    const status = snapshot?.status ?? 'idle';
    if (purgeSeen !== null && status !== purgeSeen && snapshot) {
      const msg = purgeAnnouncement(snapshot);
      if (msg) {
        liveAnnouncer.announce(msg, { politeness: 'polite', channel: 'settings-status' });
      }
    }
    purgeSeen = status;
  });

  $effect(() => {
    const snapshot = stagedSnapshot;
    if (isLoading) return;
    const status = snapshot?.status ?? 'idle';
    if (stagedSeen !== null && status !== stagedSeen && snapshot) {
      const msg = releaseAnnouncement(snapshot);
      if (msg) {
        liveAnnouncer.announce(msg, { politeness: 'polite', channel: 'settings-status' });
      }
    }
    stagedSeen = status;
  });
</script>

<!-- ─────────────────────────────── shared cells ─────────────────────────────── -->

{#snippet actionRow(
  label: string,
  onclick: () => void,
  opts: { disabled?: boolean; busy?: boolean; destructive?: boolean; ariaLabel?: string } = {}
)}
  <!-- An action in a list: tint text (red for a destructive one), dimmed while unavailable. -->
  <GroupedList.Row {onclick} disabled={opts.disabled} busy={opts.busy} aria-label={opts.ariaLabel}>
    <span
      class="text-body md:text-sm {opts.disabled
        ? 'text-muted-foreground-dim'
        : opts.destructive
          ? 'text-destructive-text'
          : 'text-primary'}">{label}</span
    >
    {#snippet trailing()}
      {#if opts.busy}
        <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
      {/if}
    {/snippet}
  </GroupedList.Row>
{/snippet}

{#snippet pathRow(label: string, value: string | null | undefined)}
  <GroupedList.Row {label}>
    <span class="text-subheadline text-muted-foreground font-mono break-all select-text md:text-xs"
      >{pathText(value)}</span
    >
  </GroupedList.Row>
{/snippet}

{#snippet copyButton(copied: boolean, onclick: () => void, label: string)}
  <!-- 44pt on touch, 32px with a mouse. -->
  <Button
    variant="ghost"
    size="icon"
    class="shrink-0 pointer-coarse:size-11"
    {onclick}
    aria-label={copied ? 'Copied' : label}
    title={label}
  >
    {#if copied}
      <Check class="text-primary size-4" aria-hidden="true" />
    {:else}
      <Copy class="size-4" aria-hidden="true" />
    {/if}
  </Button>
{/snippet}

{#snippet settingsFailedSection()}
  <!-- The settings document did not load: say so once, at the top of each section built from
       it, with the way out. -->
  {#if settingsFailed}
    <GroupedList.Section
      footer="The paths, providers and switches here come from this server’s settings. Check that the server is running, then try again."
    >
      <LoadErrorState
        variant="row"
        grouped={false}
        title="Couldn’t load this server’s settings"
        retryLabel="Try again"
        retrying={isLoading}
        onRetry={() => {
          if (isLoading) return;
          isLoading = true;
          loadAttempt += 1;
        }}
      />
    </GroupedList.Section>
  {/if}
{/snippet}

{#snippet loadingSection()}
  <div class="flex items-center justify-center py-16" role="status" aria-label="Loading">
    <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
  </div>
{/snippet}

<!-- ─────────────────────── the section list (root / pane) ───────────────────── -->

{#snippet sectionList(pane: boolean)}
  <!-- One list, two presentations: the phone's Settings root (rows push ?tab=X) and the
       desktop pane list (rows select a pane in place, the current one highlighted). Built from
       the visible sections, so role gating lives in one place (sections.ts). -->
  {#snippet row(id: SectionId, icon?: typeof Users, value?: string, unsaved = false)}
    {#if canSee(id)}
      {@const selected = pane && section === id}
      <GroupedList.Row
        href={sectionHref(id)}
        onclick={pane ? (e: MouseEvent) => selectPane(e, id) : undefined}
        {icon}
        iconClass={selected ? PANE_TILE_SELECTED : undefined}
        label={labelOf(id)}
        {value}
        {selected}
        chevron={!pane}
        class={pane ? `${PANE_ROW} ${selected ? PANE_SELECTED : ''}` : undefined}
      >
        {#snippet trailing()}
          {#if unsaved}
            <span
              data-slot="unsaved-indicator"
              class="bg-primary size-2 shrink-0 rounded-full"
              title="Unsaved changes"
              aria-hidden="true"
            ></span>
            <span class="sr-only">Unsaved changes</span>
          {/if}
        {/snippet}
      </GroupedList.Row>
    {/if}
  {/snippet}

  {#if user}
    {@const selected = pane && section === 'account'}
    <!-- The account, as its own cell at the top — the Apple Account row of iOS Settings. -->
    <GroupedList.Section>
      <GroupedList.Row
        href={sectionHref('account')}
        onclick={pane ? (e: MouseEvent) => selectPane(e, 'account') : undefined}
        label={displayName}
        sublabel={demo ? 'Demo account' : 'Account, passkeys and mobile app'}
        {selected}
        chevron={!pane}
        class={selected ? PANE_SELECTED : undefined}
        aria-label="Account, {displayName}"
      >
        {#snippet leading()}
          {@render avatar(
            displayName,
            user.email,
            pane ? 'size-9 text-[14px]' : 'size-12 text-headline'
          )}
        {/snippet}
      </GroupedList.Row>
    </GroupedList.Section>
  {/if}

  <!-- Section headers are <h2>s under the nav bar's <h1> (VoiceOver's rotor jumps between them on
       a page that runs to 2000px on a phone) — except in the desktop pane list, which is
       navigation (a <nav> landmark) and must not put "Library" ahead of the page's own <h1>. -->
  <GroupedList.Section headingLevel={pane ? undefined : 2} header="Library">
    {@render row('sources', FolderInput)}
    {@render row('providers', Radar, providersValue)}
    {@render row('output', FolderOutput)}
  </GroupedList.Section>

  {#if canSee('instance')}
    <GroupedList.Section headingLevel={pane ? undefined : 2} header="Server">
      {@render row('instance', KeyRound, undefined, instanceDirty)}
    </GroupedList.Section>
  {/if}

  {#if canSee('people')}
    <GroupedList.Section headingLevel={pane ? undefined : 2} header="Sharing">
      {@render row('people', Users)}
    </GroupedList.Section>
  {/if}

  <!-- The version only on the root list: an edge build's "v2.5.1-edge.g9b8feac" is wider than
       the pane list leaves beside the label, which then ran under it. The Updates pane shows it. -->
  <GroupedList.Section>
    {@render row('updates', CircleArrowUp, version && !pane ? `v${version}` : undefined)}
    {@render row('diagnostics', FlaskConical)}
  </GroupedList.Section>
{/snippet}

<!-- ───────────────────────────────── sections ───────────────────────────────── -->

{#snippet sourcesSection()}
  {#snippet sourcesFooter()}
    <p>
      MusicHoarder reads your original audio files from this folder without modifying them, then
      copies organized tracks into your library. Audio fingerprinting is configured on the server.
    </p>
    <p class="mt-1">
      These locations are managed by the server administrator and require a server restart to
      change.
    </p>
  {/snippet}

  <GroupedList.Section headingLevel={2} header="Source directories" footer={sourcesFooter}>
    {@render pathRow('Primary source', settings?.paths.sourceDirectory)}
    {@render pathRow('Audio fingerprinting tool', settings?.paths.fpcalcPath)}
  </GroupedList.Section>

  <!-- Spotify (sync source) -->
  {@const spotifySaveErrorId = saveResult && !saveResult.success ? 'spotify-save-error' : undefined}
  {@const spotifyErrorId = spotifyError ? 'spotify-error' : undefined}
  {@const spotifyInvalid = spotifySaveErrorId || spotifyErrorId ? true : undefined}
  {#snippet spotifyFooter()}
    <div class="flex flex-col gap-2">
      {#if saveResult}
        <StatusLine id={spotifySaveErrorId} tone={saveResult.success ? 'success' : 'error'}>
          {saveResult.message}
        </StatusLine>
      {/if}
      {#if spotifyError}
        <StatusLine id={spotifyErrorId} tone="error">{spotifyError}</StatusLine>
      {/if}
      <p>Pulls liked songs, playlists and release metadata. Audio is never streamed.</p>
      {#if spotifyStatus?.connected && !spotifyStatus.canSaveLikes}
        <p>Reconnect Spotify so songs you like here can be saved to your Spotify Liked Songs.</p>
      {/if}
      <!-- Open until Spotify is connected: the steps are what someone setting it up needs. -->
      <details open={!spotifyStatus?.connected}>
        <summary class={SUMMARY}>How to get Spotify API credentials</summary>
        <ol class="list-inside list-decimal space-y-1">
          <li>
            Open the
            <a
              href="https://developer.spotify.com/dashboard"
              target="_blank"
              rel="noopener noreferrer"
              class={INLINE_LINK}>Spotify Developer Dashboard</a
            >.
          </li>
          <li>Create a new app (or use an existing one).</li>
          <li>
            Add the redirect URI above under <em>Settings → Redirect URIs</em>. Spotify does not
            allow <code class="bg-muted rounded px-1">localhost</code> — use a loopback IP like
            <code class="bg-muted rounded px-1">127.0.0.1</code>.
          </li>
          <li>Copy the Client ID and Client Secret here.</li>
        </ol>
      </details>
    </div>
  {/snippet}

  <GroupedList.Section headingLevel={2} header="Spotify sync source" footer={spotifyFooter}>
    <!-- When the connection was made is said here, not in the Spotify page's header. -->
    <GroupedList.Row
      label="Status"
      value={spotifyValue}
      sublabel={spotifyStatus?.connected && spotifyStatus.connectedAt
        ? `Since ${formatDate(spotifyStatus.connectedAt)}`
        : undefined}
    >
      {#snippet trailing()}
        {#if spotifyStatus?.connected}
          <CircleCheck class="text-primary size-5" aria-hidden="true" />
        {/if}
      {/snippet}
    </GroupedList.Row>
    <FieldRow label="Client ID" for="client-id">
      {#snippet control({ describedBy })}
        <Input
          id="client-id"
          type="text"
          autocapitalize="off"
          autocorrect="off"
          spellcheck={false}
          enterkeyhint="next"
          placeholder="Your Spotify Client ID"
          bind:value={clientId}
          oninput={() => {
            saveResult = null;
            spotifyError = null;
          }}
          aria-invalid={spotifyInvalid}
          aria-describedby={joinDescribedBy(spotifySaveErrorId, spotifyErrorId, describedBy)}
          disabled={!admin}
          class="font-mono"
        />
      {/snippet}
    </FieldRow>
    <FieldRow
      label="Client secret"
      for="client-secret"
      hint={savedCredentials?.hasClientSecret && !clientSecret
        ? 'Already saved — enter a new value to replace it.'
        : undefined}
    >
      {#snippet control({ describedBy })}
        <div class="flex items-center gap-2">
          <Input
            id="client-secret"
            type={showSecret ? 'text' : 'password'}
            autocapitalize="off"
            autocorrect="off"
            spellcheck={false}
            autocomplete="off"
            placeholder={savedCredentials?.hasClientSecret
              ? '••••••••••••••••'
              : 'Your Spotify Client Secret'}
            bind:value={clientSecret}
            oninput={() => {
              saveResult = null;
              spotifyError = null;
            }}
            aria-invalid={spotifyInvalid}
            aria-describedby={joinDescribedBy(spotifySaveErrorId, spotifyErrorId, describedBy)}
            disabled={!admin}
            class="min-w-0 flex-1 font-mono"
          />
          <Button
            type="button"
            variant="gray"
            class="h-11 shrink-0 rounded-full px-4 md:h-8 md:px-3"
            onclick={() => (showSecret = !showSecret)}
            aria-pressed={showSecret}
          >
            {showSecret ? 'Hide' : 'Show'}
          </Button>
        </div>
      {/snippet}
    </FieldRow>
    <!-- Only from the settings document: before it loads (and for the demo, which cannot read
         it) the fallback would be a made-up loopback address, not this server's. -->
    {#if settings}
      <!-- Shown whole (wrapping, select-all) rather than in a read-only field that cut it off at
           a phone's or a tablet pane's width: it has to be typed or pasted exactly. -->
      <FieldRow label="Redirect URI" hint="Add this exact URI to your Spotify app’s redirect URIs.">
        <div class="flex items-center gap-1">
          <p class="text-body min-w-0 flex-1 font-mono break-all select-all md:text-xs">
            {redirectUri}
          </p>
          {@render copyButton(redirectCopied, copyRedirectUri, 'Copy redirect URI')}
        </div>
      </FieldRow>
    {/if}
    {#if (settings?.spotify.scopes ?? []).length > 0}
      <FieldRow label="Scopes requested">
        <div class="flex flex-wrap gap-1.5">
          {#each settings?.spotify.scopes ?? [] as scope (scope)}
            <Badge variant="secondary" class="font-mono">{scope}</Badge>
          {/each}
        </div>
      </FieldRow>
    {/if}
    {@render actionRow('Save credentials', handleSaveCredentials, {
      disabled: !admin || !clientId.trim() || !clientSecret.trim(),
      busy: isSaving
    })}
    {#if spotifyStatus?.connected && !spotifyStatus.canSaveLikes}
      {@render actionRow('Reconnect Spotify', handleConnectSpotify, { busy: isConnecting })}
    {/if}
    {#if spotifyStatus?.connected}
      {@render actionRow('Disconnect Spotify…', () => (disconnectOpen = true), {
        destructive: true
      })}
    {:else}
      {@render actionRow('Connect Spotify', handleConnectSpotify, {
        disabled: !savedCredentials?.hasClientSecret,
        busy: isConnecting
      })}
    {/if}
  </GroupedList.Section>

  <AlertDialog.Root bind:open={disconnectOpen}>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Disconnect Spotify?</AlertDialog.Title>
        <AlertDialog.Description>
          Liked songs and playlists stop syncing until you connect again.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <!-- Every Action here closes its dialog before starting its work (the Action would close
             it after the handler anyway), so a failure's toast never lands under a stale confirm
             or leaves a purge armed for a second one. -->
        <AlertDialog.Action
          variant="destructive"
          onclick={() => {
            disconnectOpen = false;
            void handleDisconnectSpotify();
          }}
        >
          Disconnect
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>

  <!-- Soulseek & sync (read-only status) -->
  {#if admin}
    <GroupedList.Section
      headingLevel={2}
      header="Soulseek and sync"
      footer="Read-only: both are configured with server environment variables."
    >
      <GroupedList.Row
        label="Soulseek"
        sublabel={soulseekStatus?.configured
          ? soulseekStatus.version
            ? `Version ${soulseekStatus.version}`
            : undefined
          : soulseekSyncLoaded && soulseekStatus
            ? 'Searches the Soulseek network for better-quality copies of your tracks.'
            : undefined}
        value={soulseekValue}
      >
        {#snippet trailing()}
          {#if soulseekStatus?.configured && soulseekStatus.connected}
            <CircleCheck class="text-primary size-5" aria-hidden="true" />
          {/if}
        {/snippet}
      </GroupedList.Row>
      <GroupedList.Row
        label="Library sync"
        sublabel={!soulseekSyncLoaded || !syncStatus
          ? undefined
          : syncStatus.mode === 'Push'
            ? 'Pushing built tracks to the receiving deployment.'
            : syncStatus.mode === 'Receive'
              ? 'Receiving tracks pushed from another deployment.'
              : 'This deployment neither pushes nor receives.'}
        value={syncValue}
      />
      {#if soulseekSyncLoaded && syncStatus?.mode === 'Push'}
        <GroupedList.Row label="Synced" value={syncStatus.outbox.synced.toLocaleString()} />
        <GroupedList.Row
          label="Pending"
          value={(syncStatus.outbox.pending + syncStatus.outbox.uploading).toLocaleString()}
        />
        <GroupedList.Row label="Failed" value={syncStatus.outbox.failed.toLocaleString()} />
        <GroupedList.Row
          label="Remote better"
          value={syncStatus.outbox.skippedRemoteBetter.toLocaleString()}
        />
      {/if}
    </GroupedList.Section>
  {/if}

  <!-- YouTube cookies for yt-dlp: an instance-wide credential, so admin-only (not even read by the demo). -->
  {#if admin}
    <YouTubeCookiesCard />
  {/if}

  <!-- Download staging (admin-only housekeeping) -->
  {#if admin && settings?.downloads.enabled}
    {#snippet stagingFooter()}
      <div class="flex flex-col gap-2">
        {#if stagedToggleError}
          <StatusLine tone="error">{stagedToggleError}</StatusLine>
        {/if}
        {#if stagedStartError}
          <StatusLine tone="error">{stagedStartError}</StatusLine>
        {/if}
        <p>
          Every download is indexed from the staging folder and copied into your library, so it is
          stored twice. Releasing deletes the staged copy once the library copy has been verified
          (present, readable, matching duration and size) — the library copy is then the only one. A
          release runs in the background; its progress is here when you come back.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section headingLevel={2} header="Download staging" footer={stagingFooter}>
      <SwitchRow
        label="Release staged copies automatically"
        sublabel="An hourly sweep releases downloads built more than {stagedPreview?.graceMinutes ??
          15} minutes ago. Off by default."
        checked={settings.downloads.releaseStagedSources}
        disabled={stagedToggleBusy}
        busy={stagedToggleBusy}
        onCheckedChange={(v) => void onToggleReleaseStagedSources(v)}
      />
      <GroupedList.Row label="Staged copies waiting">
        <span class="text-subheadline text-muted-foreground md:text-xs">
          {#if !stagedPreview}
            Loading…
          {:else if stagedPreview.unavailableReason}
            Not available on this deployment ({stagedPreview.unavailableReason}).
          {:else}
            <span class="tabular-nums">{stagedPreview.eligible.toLocaleString()}</span> files ·
            {formatBytes(stagedPreview.eligibleBytes)} reclaimable ·
            <span class="tabular-nums">{stagedPreview.released.toLocaleString()}</span> already
            released ({formatBytes(stagedPreview.releasedBytes)})
          {/if}
        </span>
      </GroupedList.Row>
      <!-- Red: it deletes the staged copies for good, leaving the library copy the only one. -->
      {@render actionRow('Release now…', () => (releaseDialogOpen = true), {
        destructive: true,
        disabled: releaseDisabled,
        busy: stagedRunning
      })}
      {#if stagedSnapshot && stagedSnapshot.status !== 'idle'}
        <StagedSourceReleaseBanner snapshot={stagedSnapshot} />
      {/if}
    </GroupedList.Section>

    <AlertDialog.Root bind:open={releaseDialogOpen}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Release staged copies now?</AlertDialog.Title>
          <AlertDialog.Description>
            {stagedPreview?.eligible.toLocaleString() ?? 0} staged files are deleted once each library
            copy checks out. This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              releaseDialogOpen = false;
              void handleReleaseStagedSources();
            }}
          >
            Release
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>
  {/if}
{/snippet}

{#snippet providersSection()}
  <ProviderModulesPanel
    categories={providerCategories}
    loading={isLoading && !providerCategories}
    failed={providersFailed}
    {admin}
    {demo}
    onRetry={() => {
      if (isLoading) return;
      isLoading = true;
      providersFailed = false;
      loadAttempt += 1;
    }}
    onCategoriesChange={(next) => {
      providerCategories = next;
    }}
    onModuleUpdated={syncSettingsForModule}
    onCategoryReset={(updated) => {
      for (const mod of updated.providers) syncSettingsForModule(mod);
    }}
    onAnnounce={(message) => {
      liveAnnouncer.announce(message, { politeness: 'polite', channel: 'settings-status' });
    }}
  />

  <!-- An API too old to report the choice would ignore the switch, so it is not offered there. -->
  {#if admin && settings?.lyricsTranscription.enabled && settings.lyricsTranscription.autoSyncChosen !== undefined}
    {#snippet autoSyncFooter()}
      <div class="flex flex-col gap-2">
        {#if autoSyncError}
          <StatusLine tone="error">{autoSyncError}</StatusLine>
        {/if}
        <p>
          Songs without synced lyrics are sent, whole, to the transcription provider: their official
          words get timed to the music, and songs with none get the words the AI hears. It works
          from the newest and oldest songs inward and leaves part of the provider's hourly and daily
          allowance for the AI lyrics button. A provider that bills per minute charges for every
          song.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section
      header="Background lyrics automation"
      headingLevel={2}
      footer={autoSyncFooter}
    >
      <SwitchRow
        label="AI-timed lyrics in the background"
        sublabel="Gives every song without synced lyrics AI-timed ones, a few at a time."
        checked={settings.lyricsTranscription.autoSync ?? false}
        busy={autoSyncSaving > 0}
        onCheckedChange={(v) => void toggleAutoSync(v)}
      />
    </GroupedList.Section>
  {/if}
{/snippet}

{#snippet outputSection()}
  {#snippet outputFooter()}
    <p>
      Where your organized music library is saved after tracks are matched and tagged, arranged by
      artist, album, and track number.
    </p>
    <p class="mt-1">
      This folder is managed by the server administrator and requires a server restart to change.
      Custom folder and filename layouts are coming.
    </p>
  {/snippet}

  <GroupedList.Section footer={outputFooter}>
    {@render pathRow('Destination', settings?.paths.destinationDirectory)}
  </GroupedList.Section>

  <!-- An API too old to report the setting would ignore the switch, so it is not offered there. -->
  {#if admin && settings?.downloads.autoDownloadMusicVideos !== undefined}
    {#snippet musicVideosFooter()}
      <div class="flex flex-col gap-2">
        {#if videoAutoError}
          <StatusLine tone="error">{videoAutoError}</StatusLine>
        {/if}
        <p>
          A song's music video plays behind Now Playing. MusicHoarder looks for one for every song;
          with this on, it also downloads it, but only when it is confident: the picture really
          moves (no album cover, lyric card, slideshow or visualizer), the upload names the song's
          own artist and title, and it is about as long as the song. A clip is around 60 MB.
          Anything less certain waits for you under Choose video, and Manage → History says which
          videos were picked automatically.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section header="Music videos" footer={musicVideosFooter}>
      <SwitchRow
        label="Download music videos automatically"
        sublabel="Real moving videos by the song's own artist, about 60 MB each. Off by default."
        checked={settings.downloads.autoDownloadMusicVideos ?? false}
        busy={videoAutoSaving > 0}
        onCheckedChange={(v) => void toggleAutoDownloadVideos(v)}
      />
    </GroupedList.Section>
  {/if}

  <MusicVideoAuditCard {admin} />

  <!-- Danger zone (real purge actions). Here rather than under Account: both delete what the
       pipeline built — enrichment state and the destination copies — not anything personal. -->
  {#if admin}
    {#snippet dangerFooter()}
      <div class="flex flex-col gap-2">
        {#if purgeStartError}
          <StatusLine tone="error">{purgeStartError}</StatusLine>
        {/if}
        <p>
          <span class="text-foreground">Reset enrichment data</span> keeps your scanned files and
          fingerprints, and clears enrichment results, provider attempts, lyrics, duplicate
          detection and library-build status for every song.
          <span class="text-foreground">Purge all data</span> removes every song, provider attempt and
          cached Spotify match, so the next run re-scans and re-fingerprints from source. Both delete
          the files copied to the destination folder; source files are never touched — but a download
          whose staged copy was released has no other copy. Make sure no job is running.
        </p>
      </div>
    {/snippet}

    <GroupedList.Section headingLevel={2} header="Danger zone" footer={dangerFooter}>
      {@render actionRow('Reset enrichment data…', () => (resetDialogOpen = true), {
        destructive: true,
        disabled: purgeRunning || purgeStarting,
        busy: purgeRunning && purgeSnapshot?.mode === 'post-fingerprint'
      })}
      {@render actionRow('Purge all data…', () => (purgeAllDialogOpen = true), {
        destructive: true,
        disabled: purgeRunning || purgeStarting,
        busy: purgeRunning && purgeSnapshot?.mode === 'all'
      })}
      {#if purgeSnapshot && purgeSnapshot.status !== 'idle'}
        <PurgeStatusBanner snapshot={purgeSnapshot} />
      {/if}
    </GroupedList.Section>

    <!-- Alert bodies stay one or two sentences (the full consequences are in the footer above),
         so they never scroll at larger text sizes. -->
    <AlertDialog.Root bind:open={resetDialogOpen}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Reset enrichment data?</AlertDialog.Title>
          <AlertDialog.Description>
            Every song is re-enriched from its fingerprint, and the destination copies are deleted.
            This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              resetDialogOpen = false;
              void handlePurge('post-fingerprint');
            }}
          >
            Reset
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>

    <AlertDialog.Root bind:open={purgeAllDialogOpen} onOpenChange={onPurgeAllDialogOpenChange}>
      <AlertDialog.Content>
        <AlertDialog.Header>
          <AlertDialog.Title>Purge all data?</AlertDialog.Title>
          <AlertDialog.Description>
            Every song record and the destination copies are deleted, and any grading history with
            them. This cannot be undone.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <div class="flex flex-col gap-1.5">
          <!-- One span: Label is a flex box, and loose words around a <b> become flex items with the
               gap on both sides ("Type  DELETE  to confirm"). -->
          <Label
            for="purge-all-confirm"
            class="text-footnote text-muted-foreground font-normal md:text-xs"
          >
            <span
              >Type <b class="text-foreground font-semibold">{PURGE_ALL_CONFIRM_WORD}</b> to confirm</span
            >
          </Label>
          <Input
            id="purge-all-confirm"
            autocomplete="off"
            autocapitalize="characters"
            autocorrect="off"
            spellcheck={false}
            bind:value={purgeAllConfirmText}
            placeholder={PURGE_ALL_CONFIRM_WORD}
          />
        </div>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <!-- Closing also clears the typed word, so the next purge asks for it again. -->
          <AlertDialog.Action
            variant="destructive"
            disabled={!purgeAllConfirmed}
            onclick={() => {
              onPurgeAllDialogOpenChange(false);
              void handlePurge('all');
            }}
          >
            Purge all data
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>
  {/if}
{/snippet}

{#snippet accountSection()}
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
            You’re signed in as the demo account. You can browse and play the seeded library, but
            the demo can’t change settings — scanning, editing, approving, deleting and the rest are
            turned off.
          </p>
        {:else}
          <p>You sign in with an emailed link or a passkey — there are no passwords.</p>
        {/if}
        {#if admin}
          <!-- Was a Privacy section holding one "Soon" row; the news fits in a sentence. -->
          <p>
            MusicHoarder ships no telemetry — track names, artists and paths never leave your
            server. An opt-in for anonymous pipeline-performance stats is coming.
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
              bind:value={nameDraft}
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
            {@render actionRow('Send a test notification', handleTestPush, {
              busy: pushTesting
            })}
          {/if}
        {:else if pushStatus === 'denied'}
          <GroupedList.Row
            icon={BellOff}
            label="Notifications are blocked"
            sublabel={unblockHint}
          />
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
              {@render avatar(accountName, account.email, 'size-8 text-[13px]')}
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
            Sign in with {passkeyUnlockPhrase(platform)} — no email needed. Add one on each device you
            use. Keep an email that can receive sign-in links so you can always get back in.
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
          {#if passkeysLoading}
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
                bind:value={newPasskeyName}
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
          {@render actionRow('Add a passkey', handleAddPasskey, { busy: isAddingPasskey })}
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
{/snippet}

{#snippet peopleSection()}
  {#if admin}
    <PeopleCard personId={person} bind:title={personTitle} />
  {:else}
    <GroupedList.Section>
      <GroupedList.Row label="Only an administrator can invite people and share music." />
    </GroupedList.Section>
  {/if}
{/snippet}

{#snippet updatesSection()}
  {#if version}
    <GroupedList.Section>
      <GroupedList.Row label="Current version" value="v{version}" />
    </GroupedList.Section>
  {/if}

  <GroupedList.Section
    headingLevel={2}
    header="Update command"
    footer="Run this in your compose stack’s directory. It pulls the latest images and recreates the containers — your database and library are untouched."
  >
    <div class="flex items-center gap-2 py-1 pr-2 pl-4">
      <code class="text-subheadline min-w-0 flex-1 py-2 font-mono break-words select-all md:text-xs"
        >{UPDATE_CMD}</code
      >
      {@render copyButton(updateCmdCopied, copyUpdateCommand, 'Copy update command')}
    </div>
  </GroupedList.Section>

  <GroupedList.Section
    headingLevel={2}
    header="Automatic updates"
    footer="When a newer release is out, a banner across the app says so — this page is the reference copy of the same instructions."
  >
    <p class="text-subheadline px-4 py-3 md:text-sm">
      Running <a
        href="https://github.com/ofkm/arcane"
        target="_blank"
        rel="noopener noreferrer"
        class={INLINE_LINK}>Arcane</a
      >? Add the <code class="bg-muted rounded px-1 font-mono">arcane.stack.auto-update</code> label to
      your compose stack to let it pull and redeploy new releases for you.
    </p>
  </GroupedList.Section>
{/snippet}

{#snippet diagnosticsSection()}
  <GroupedList.Section>
    <GroupedList.Row
      href="/grader-trial"
      icon={FlaskConical}
      label="Grader trial"
      sublabel="Shadow AI grading benchmarks and latency"
      chevron
    />
    <GroupedList.Row
      href="/performance"
      icon={TrendingUp}
      label="Performance"
      sublabel="Pipeline version snapshots and config diffs"
      chevron
    />
  </GroupedList.Section>
{/snippet}

<!-- ───────────────────────────────── the page ───────────────────────────────── -->

<svelte:window onbeforeunload={handleBeforeUnload} />

<div class="bg-background-grouped flex min-h-0 flex-1" bind:clientWidth={pageWidth}>
  {#if showPaneList}
    <!-- Desktop: the pane list, like macOS System Settings' sidebar. Its own scroller; its
         header lines up with the nav bar's 48px row and hairline across the split. -->
    <nav
      aria-label="Settings sections"
      class="border-separator flex w-[212px] shrink-0 flex-col border-r lg:w-[260px]"
    >
      <ScrollArea class="min-h-0 flex-1 [--mh-subheader-h:49px]" viewportClass="overscroll-contain">
        <div class="border-separator bg-background-grouped sticky top-0 z-10 shrink-0 border-b">
          <p class="flex h-12 items-center px-4 text-[17px] leading-[22px] font-semibold lg:px-5">
            Settings
          </p>
        </div>
        <div class="flex flex-col gap-6 px-2 pt-4 pb-6 lg:px-3">
          {@render sectionList(true)}
        </div>
      </ScrollArea>
    </nav>
  {/if}

  <!-- The page's primary scroller, with the nav bar as its first child so the large title
       scrolls away and the bar collapses. Keyed on the section and person: stacked (a phone, a
       narrow window) each is a new page and must open at its top, not at the previous page's
       scroll offset. -->
  <!-- Keep provider saves and their optimistic state alive while other sections are open. -->
  <div class="min-h-0 min-w-0 flex-1" class:hidden={section !== 'providers'}>
    <ScrollArea class="h-full" viewportClass="overscroll-contain">
      <PageToolbarV2 title={barTitle} back={barBack} {largeTitle} grouped />
      <div class="flex w-full max-w-2xl flex-col gap-8 pt-2 pb-8 md:px-7 md:pt-6">
        {@render settingsFailedSection()}
        {@render providersSection()}
      </div>
    </ScrollArea>
  </div>
  <!-- Keep admin instance-setting drafts alive across pane switches once first opened. -->
  {#if instanceMounted && canSee('instance')}
    <div class="min-h-0 min-w-0 flex-1" class:hidden={section !== 'instance'}>
      <ScrollArea
        class="h-full"
        viewportClass="overscroll-contain"
        bind:viewportRef={instanceScrollViewport}
      >
        <PageToolbarV2 title={barTitle} back={barBack} {largeTitle} grouped />
        <div class="flex w-full max-w-2xl flex-col gap-8 pt-2 pb-8 md:px-7 md:pt-6">
          <InstanceSettingsCard
            bind:this={instanceCard}
            active={section === 'instance'}
            bind:dirty={instanceDirty}
          />
        </div>
      </ScrollArea>
    </div>
  {/if}
  {#if section !== 'providers' && section !== 'instance'}
    {#key `${section}|${person ?? ''}`}
      <ScrollArea class="min-h-0 min-w-0 flex-1" viewportClass="overscroll-contain">
        <PageToolbarV2 title={barTitle} back={barBack} {largeTitle} grouped />

        <!-- At md+ the column starts on the nav bar's 28px gutter, so the cards line up under the
           title (or the Back button) as inset-grouped cells do under an iOS large title. It is
           not centred: in a wide window a centred column drifted hundreds of pixels away from a
           title pinned to the left. -->
        <div class="flex w-full max-w-2xl flex-col gap-8 pt-2 pb-8 md:px-7 md:pt-6">
          {#if section === null}
            {@render sectionList(false)}
          {:else if section === 'account'}
            {@render accountSection()}
          {:else if section === 'people'}
            {@render peopleSection()}
          {:else if section === 'updates'}
            {@render updatesSection()}
          {:else if section === 'diagnostics'}
            {@render diagnosticsSection()}
          {:else if isLoading}
            {@render loadingSection()}
          {:else}
            {@render settingsFailedSection()}
            {#if section === 'sources'}
              {@render sourcesSection()}
            {:else if section === 'output'}
              {@render outputSection()}
            {/if}
          {/if}
        </div>
      </ScrollArea>
    {/key}
  {/if}
</div>

<AlertDialog.Root
  bind:open={leaveDialogOpen}
  onOpenChange={(open) => {
    if (!open) pendingLeaveHref = null;
  }}
>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Unsaved changes</AlertDialog.Title>
      <AlertDialog.Description>
        You have unsaved changes in Keys and integrations. Leaving Settings will discard them.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel onclick={cancelLeave}>Keep editing</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={confirmLeave}>
        Discard changes
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<script lang="ts">
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import type { SettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import {
    clearFailedScrobbles,
    disconnectLastFm,
    disconnectListenBrainz,
    fetchScrobblingStatus,
    retryFailedScrobbles,
    saveListenBrainzSettings,
    startLastFmConnect,
    testLastFmConnection,
    testListenBrainzConnection,
    updateScrobblingPreferences,
    type ScrobblingStatusResponse
  } from '#lib/api-client.ts';
  import { formatRelativeTime } from '#lib/formatters.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { toast } from 'svelte-sonner';
  import { Loader2, RefreshCw } from '@lucide/svelte';

  const DEFAULT_LB_URL = 'https://api.listenbrainz.org';

  // Callback redirects carry allowlisted codes, never free text, so a crafted ?lastfm_error=
  // query parameter cannot inject arbitrary copy into banners or toasts.
  const LASTFM_CALLBACK_ERRORS: Record<string, string> = {
    missing_token: 'Last.fm did not return an authorization token. Try connecting again.',
    invalid_state: 'Your Last.fm authorization session expired. Try connecting again.',
    session_failed: 'Last.fm could not complete the connection. Try again.',
    callback_failed: 'Could not complete Last.fm connection. Try again.'
  };

  type Feedback = { tone: 'success' | 'error'; message: string };

  type Props = {
    admin: boolean;
    settingsState: SettingsState;
    initialLbFeedback?: Feedback | null;
    initialLbEditing?: boolean;
  };

  const {
    admin,
    settingsState,
    initialLbFeedback = null,
    initialLbEditing = false
  }: Props = $props();

  const headingBaseId = $props.id();
  const lastFmHeadingId = `${headingBaseId}-lastfm`;
  const listenBrainzHeadingId = `${headingBaseId}-listenbrainz`;

  let status = $state<ScrobblingStatusResponse | null>(
    untrack(() => settingsState.account.scrobblingStatus)
  );
  let loaded = $state(untrack(() => settingsState.account.scrobblingLoaded));
  let failed = $state(untrack(() => settingsState.account.scrobblingFailed));
  let inFlight = false;
  let refreshedActiveQueueOnMount = false;

  let lbBaseUrl = $state(
    untrack(() => settingsState.account.scrobblingStatus?.listenBrainzBaseUrl ?? DEFAULT_LB_URL)
  );
  let lbToken = $state('');
  let lbEditing = $state(untrack(() => initialLbEditing));

  let lastFmBusy = $state(false);
  let lastFmTesting = $state(false);
  let disconnecting = $state<'Last.fm' | 'ListenBrainz' | null>(null);
  let lastFmFeedback = $state<{ tone: 'success' | 'error'; message: string } | null>(null);

  const LB_FEEDBACK_ERROR_ID = 'lb-feedback-error';
  let lbSaving = $state(false);
  let lbTesting = $state(false);
  let lbDisconnecting = $state(false);
  let lbFeedback = $state<Feedback | null>(untrack(() => initialLbFeedback));
  const lbHasError = $derived(lbFeedback?.tone === 'error');

  let prefsBusy = $state(false);

  let queueAction = $state<'refresh' | 'retry' | 'clear' | null>(null);
  let queueFeedback = $state<{ tone: 'success' | 'error'; message: string } | null>(null);

  let lastFmRowEl = $state<HTMLDivElement | null>(null);
  let lastFmConnectBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);
  let listenBrainzRowEl = $state<HTMLDivElement | null>(null);
  let listenBrainzEditBtn = $state<HTMLButtonElement | HTMLAnchorElement | null>(null);

  function applyStatus(next: ScrobblingStatusResponse) {
    // A refresh must not replace the address being typed in the open form.
    const typing = loaded && (lbEditing || !status?.listenBrainzConnected);
    if (!typing) lbBaseUrl = next.listenBrainzBaseUrl || DEFAULT_LB_URL;
    status = next;
    loaded = true;
    failed = false;
    settingsState.account.scrobblingStatus = next;
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingFailed = false;
  }

  function loadStatus(force = false) {
    if (inFlight) return;
    if (!force && (loaded || failed)) return;
    inFlight = true;
    void (async () => {
      try {
        const res = await fetchScrobblingStatus();
        applyStatus(res);
      } catch {
        if (loaded) return; // what is on screen is still good
        failed = true;
        settingsState.account.scrobblingFailed = true;
      } finally {
        inFlight = false;
      }
    })();
  }

  const isLoading = $derived(!failed && (!loaded || !status));
  let wasLoading = false;
  $effect(() => {
    if (isLoading && !wasLoading) {
      liveAnnouncer.announce('Loading scrobbling settings…', {
        politeness: 'polite',
        channel: 'scrobbling-loading'
      });
    }
    wasLoading = isLoading;
  });

  $effect(() => {
    if (failed) return;
    if (!loaded) {
      refreshedActiveQueueOnMount = true; // this load is the refresh
      loadStatus();
      return;
    }
    if (
      !refreshedActiveQueueOnMount &&
      status &&
      (status.queue.pendingCount > 0 || status.queue.failedCount > 0)
    ) {
      refreshedActiveQueueOnMount = true;
      loadStatus(true);
    }
  });

  // Handle Last.fm OAuth callback redirect query params (?lastfm_connected=1 | ?lastfm_error=<code>)
  let handledCallbackParam = false;
  $effect(() => {
    if (handledCallbackParam) return;
    const connected = page.url.searchParams.get('lastfm_connected');
    const errorCode = page.url.searchParams.get('lastfm_error');
    if (!connected && !errorCode) return;
    handledCallbackParam = true;

    if (connected === '1') {
      toast.success('Last.fm connected');
      lastFmFeedback = { tone: 'success', message: 'Last.fm account connected.' };
      loadStatus(true);
    } else if (errorCode) {
      const message = LASTFM_CALLBACK_ERRORS[errorCode] ?? LASTFM_CALLBACK_ERRORS.callback_failed;
      toast.error(message);
      lastFmFeedback = { tone: 'error', message };
    }

    const cleaned = new URL(page.url.href);
    cleaned.searchParams.delete('lastfm_connected');
    cleaned.searchParams.delete('lastfm_error');
    void replaceUrl(`${cleaned.pathname}${cleaned.search}`);
  });

  async function handleLastFmConnect() {
    if (lastFmBusy) return;
    lastFmBusy = true;
    lastFmFeedback = null;
    try {
      const { authorizationUrl } = await startLastFmConnect();
      window.location.assign(authorizationUrl);
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not start Last.fm connection.';
      lastFmFeedback = { tone: 'error', message: msg };
      toast.error(msg);
      lastFmBusy = false;
    }
  }

  async function handleLastFmTest() {
    if (lastFmTesting) return;
    lastFmTesting = true;
    lastFmFeedback = null;
    try {
      const res = await testLastFmConnection();
      if (res.ok) {
        const msg = res.username ? `Connected as ${res.username}.` : 'Last.fm connection verified.';
        lastFmFeedback = { tone: 'success', message: msg };
        toast.success(msg);
        loadStatus(true);
      } else {
        const msg = res.error ?? 'Last.fm connection test failed.';
        lastFmFeedback = { tone: 'error', message: msg };
      }
    } catch (err) {
      lastFmFeedback = {
        tone: 'error',
        message: err instanceof Error ? err.message : 'Last.fm connection test failed.'
      };
    } finally {
      lastFmTesting = false;
    }
  }

  // Disconnect runs from its confirm dialog, so the focus to hand on starts there.
  function activeConfirmDialog() {
    return document.activeElement?.closest<HTMLElement>('[role="alertdialog"]');
  }

  async function handleLastFmDisconnect() {
    if (lastFmBusy) return;
    const handoff = captureFocusHandoff([lastFmRowEl, activeConfirmDialog()]);
    lastFmBusy = true;
    lastFmFeedback = null;
    try {
      const next = await disconnectLastFm();
      applyStatus(next);
      toast.success('Last.fm disconnected');
      void handoff.moveAfterTick([() => lastFmConnectBtn, () => lastFmRowEl]);
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not disconnect Last.fm.';
      lastFmFeedback = { tone: 'error', message: msg };
    } finally {
      lastFmBusy = false;
    }
  }

  function handleListenBrainzStartEdit() {
    const handoff = captureFocusHandoff(listenBrainzRowEl);
    lbBaseUrl = status?.listenBrainzBaseUrl || DEFAULT_LB_URL;
    lbToken = '';
    lbFeedback = null;
    lbEditing = true;
    void handoff.moveAfterTick([
      () => (admin ? document.getElementById('lb-server-url') : null),
      () => document.getElementById('lb-user-token')
    ]);
  }

  function handleListenBrainzCancelEdit() {
    const handoff = captureFocusHandoff(listenBrainzRowEl);
    lbBaseUrl = status?.listenBrainzBaseUrl || DEFAULT_LB_URL;
    lbToken = '';
    lbFeedback = null;
    lbEditing = false;
    void handoff.moveAfterTick([() => listenBrainzEditBtn]);
  }

  async function handleListenBrainzTest() {
    if (lbTesting) return;
    lbTesting = true;
    lbFeedback = null;
    try {
      const usingDraft = lbEditing || !status?.listenBrainzConnected;
      const res = await testListenBrainzConnection({
        baseUrl: usingDraft ? lbBaseUrl.trim() || DEFAULT_LB_URL : null,
        token: usingDraft ? lbToken.trim() || null : null
      });
      if (res.ok) {
        const msg = res.username ? `Connected as ${res.username}.` : 'ListenBrainz token is valid.';
        lbFeedback = { tone: 'success', message: msg };
        toast.success(msg);
        if (!usingDraft || !lbToken.trim()) loadStatus(true);
      } else {
        lbFeedback = { tone: 'error', message: res.error ?? 'ListenBrainz token check failed.' };
      }
    } catch (err) {
      lbFeedback = {
        tone: 'error',
        message: err instanceof Error ? err.message : 'Could not test ListenBrainz connection.'
      };
    } finally {
      lbTesting = false;
    }
  }

  async function handleListenBrainzSave() {
    if (lbSaving) return;
    const handoff = captureFocusHandoff(listenBrainzRowEl);
    lbSaving = true;
    lbFeedback = null;
    try {
      const next = await saveListenBrainzSettings({
        baseUrl: lbBaseUrl.trim() || DEFAULT_LB_URL,
        token: lbToken.trim() || null
      });
      applyStatus(next);
      lbBaseUrl = next.listenBrainzBaseUrl || DEFAULT_LB_URL;
      lbToken = '';
      lbEditing = false;
      const msg = next.listenBrainzUsername
        ? `Connected as ${next.listenBrainzUsername}.`
        : 'ListenBrainz settings saved.';
      lbFeedback = { tone: 'success', message: msg };
      toast.success('ListenBrainz settings saved');
      void handoff.moveAfterTick([() => listenBrainzEditBtn]);
    } catch (err) {
      lbFeedback = {
        tone: 'error',
        message: err instanceof Error ? err.message : 'Could not save ListenBrainz settings.'
      };
    } finally {
      lbSaving = false;
    }
  }

  async function handleListenBrainzDisconnect() {
    if (lbDisconnecting) return;
    const handoff = captureFocusHandoff([listenBrainzRowEl, activeConfirmDialog()]);
    lbDisconnecting = true;
    lbFeedback = null;
    try {
      const next = await disconnectListenBrainz();
      applyStatus(next);
      lbBaseUrl = next.listenBrainzBaseUrl || DEFAULT_LB_URL;
      lbToken = '';
      lbEditing = false;
      toast.success('ListenBrainz disconnected');
      void handoff.moveAfterTick([
        () => document.getElementById('lb-user-token'),
        () => document.getElementById('lb-server-url')
      ]);
    } catch (err) {
      lbFeedback = {
        tone: 'error',
        message: err instanceof Error ? err.message : 'Could not disconnect ListenBrainz.'
      };
    } finally {
      lbDisconnecting = false;
    }
  }

  async function handleToggleNowPlaying(nextValue: boolean) {
    if (prefsBusy) return;
    prefsBusy = true;
    try {
      const next = await updateScrobblingPreferences(nextValue);
      applyStatus(next);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not update Now Playing preference.');
    } finally {
      prefsBusy = false;
    }
  }

  async function runQueueAction(
    action: 'refresh' | 'retry' | 'clear',
    request: () => Promise<ScrobblingStatusResponse>,
    failure: string,
    done?: string
  ) {
    if (queueAction) return;
    queueAction = action;
    queueFeedback = null;
    try {
      applyStatus(await request());
      if (done) toast.success(done);
    } catch (err) {
      const msg = err instanceof Error ? err.message : failure;
      queueFeedback = { tone: 'error', message: msg };
      toast.error(msg);
    } finally {
      queueAction = null;
    }
  }

  const handleRefreshQueue = () =>
    runQueueAction('refresh', fetchScrobblingStatus, 'Could not refresh delivery queue.');
  const handleRetryFailed = () =>
    runQueueAction(
      'retry',
      retryFailedScrobbles,
      'Could not retry failed scrobbles.',
      'Failed scrobbles queued for retry'
    );
  const handleClearFailed = () =>
    runQueueAction(
      'clear',
      clearFailedScrobbles,
      'Could not clear failed scrobbles.',
      'Failed scrobbles cleared'
    );

  const queueValue = $derived.by(() => {
    if (!status) return '';
    const { pendingCount, failedCount, lastScrobbledAtUtc } = status.queue;
    if (pendingCount > 0) {
      const failedPart = failedCount > 0 ? ` · ${failedCount} failed` : '';
      return `${pendingCount} pending${failedPart}`;
    }
    if (failedCount > 0) {
      return `${failedCount} failed`;
    }
    if (lastScrobbledAtUtc) {
      return `All caught up · ${formatRelativeTime(lastScrobbledAtUtc)}`;
    }
    return 'All caught up';
  });
</script>

{#snippet disconnectDialog(
  name: 'Last.fm' | 'ListenBrainz',
  credential: string,
  busy: boolean,
  disabled: boolean,
  disconnect: () => Promise<void>
)}
  <AlertDialog.Root
    bind:open={() => disconnecting === name, (open) => (disconnecting = open ? name : null)}
  >
    <AlertDialog.Trigger>
      {#snippet child({ props })}
        <Button
          {...props}
          variant="ghost"
          size="sm"
          class="text-destructive-text hover:text-destructive-text h-8 rounded-full px-3"
          srContext={`for ${name}`}
          {busy}
          {disabled}
        >
          Disconnect
        </Button>
      {/snippet}
    </AlertDialog.Trigger>
    <AlertDialog.Content>
      <AlertDialog.Header>
        <AlertDialog.Title>Disconnect {name}?</AlertDialog.Title>
        <AlertDialog.Description>
          Your {name} {credential} will be removed, and any pending or failed {name} scrobbles in
          the queue will be cancelled.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          onclick={() => {
            disconnecting = null;
            void disconnect();
          }}
        >
          Disconnect
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/snippet}

<GroupedList.Section
  headingLevel={2}
  header="Scrobbling"
  footer="Scrobbles send after 50% of a track or 4 minutes. Failed deliveries retry automatically."
>
  {#if failed}
    <LoadErrorState
      variant="row"
      grouped={false}
      title="Couldn’t load scrobbling settings"
      retryLabel="Try again"
      onRetry={() => {
        failed = false;
        settingsState.account.scrobblingFailed = false;
      }}
    />
  {:else if !loaded || !status}
    <GroupedList.Row
      label="Loading scrobbling settings…"
      role="status"
      aria-busy="true"
      aria-live="off"
    >
      {#snippet trailing()}
        <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
      {/snippet}
    </GroupedList.Row>
  {:else}
    <div
      bind:this={lastFmRowEl}
      tabindex="-1"
      role="group"
      aria-labelledby={lastFmHeadingId}
      data-slot="grouped-list-row"
      class="after:bg-separator relative flex flex-col gap-2 px-4 py-3 outline-hidden after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
    >
      <div class="flex items-center justify-between gap-3">
        <div class="flex min-w-0 flex-col">
          <h3 id={lastFmHeadingId} class="text-body text-foreground font-medium md:text-sm">
            Last.fm
          </h3>
          {#if status.lastFmConnected}
            <span class="text-subheadline text-muted-foreground md:text-xs">
              {status.lastFmUsername ? `Connected as ${status.lastFmUsername}` : 'Connected'}
            </span>
          {:else if status.lastFmAppConfigured}
            <span class="text-subheadline text-muted-foreground md:text-xs">Not connected</span>
          {:else}
            <span class="text-subheadline text-muted-foreground md:text-xs">
              {#if admin}
                Add Last.fm API keys in
                <a
                  href="/settings?tab=instance&group=lastfm"
                  class="text-primary underline underline-offset-2"
                >
                  Keys and integrations
                </a>
                to connect.
              {:else}
                Ask an administrator to configure Last.fm API keys.
              {/if}
            </span>
          {/if}
        </div>
        <div class="flex shrink-0 items-center gap-2">
          {#if status.lastFmConnected}
            <Button
              variant="secondary"
              size="sm"
              class="h-8 rounded-full px-3.5"
              srContext="for Last.fm"
              onclick={handleLastFmTest}
              busy={lastFmTesting}
              disabled={lastFmBusy}
            >
              {#if lastFmTesting}
                <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
              {/if}
              Test
            </Button>
            {@render disconnectDialog(
              'Last.fm',
              'session',
              lastFmBusy,
              lastFmTesting,
              handleLastFmDisconnect
            )}
          {:else if status.lastFmAppConfigured}
            <Button
              bind:ref={lastFmConnectBtn}
              variant="ghost"
              size="sm"
              class="text-primary hover:text-primary h-8 rounded-lg px-3"
              srContext="for Last.fm"
              onclick={handleLastFmConnect}
              busy={lastFmBusy}
            >
              {#if lastFmBusy}
                <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
              {/if}
              Connect
            </Button>
          {/if}
        </div>
      </div>
      {#if lastFmFeedback}
        <StatusLine tone={lastFmFeedback.tone}>{lastFmFeedback.message}</StatusLine>
      {/if}
    </div>

    <div
      bind:this={listenBrainzRowEl}
      role="group"
      aria-labelledby={listenBrainzHeadingId}
      data-slot="grouped-list-row"
      class="after:bg-separator relative flex flex-col gap-3 px-4 py-3 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
    >
      <div class="flex items-center justify-between gap-3">
        <div class="flex min-w-0 flex-col">
          <h3 id={listenBrainzHeadingId} class="text-body text-foreground font-medium md:text-sm">
            ListenBrainz
          </h3>
          {#if status.listenBrainzConnected}
            <span class="text-subheadline text-muted-foreground md:text-xs">
              {status.listenBrainzUsername
                ? `Connected as ${status.listenBrainzUsername}`
                : 'Token saved'}
            </span>
          {/if}
        </div>
        {#if status.listenBrainzConnected}
          <div class="flex shrink-0 items-center gap-2">
            {#if !lbEditing}
              <Button
                variant="secondary"
                size="sm"
                class="h-8 rounded-full px-3.5"
                srContext="for ListenBrainz"
                onclick={handleListenBrainzTest}
                busy={lbTesting}
                disabled={lbSaving || lbDisconnecting}
              >
                {#if lbTesting}
                  <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                {/if}
                Test
              </Button>
              <Button
                bind:ref={listenBrainzEditBtn}
                variant="secondary"
                size="sm"
                class="h-8 rounded-full px-3.5"
                srContext="for ListenBrainz"
                onclick={handleListenBrainzStartEdit}
                disabled={lbTesting || lbSaving || lbDisconnecting}
              >
                Edit
              </Button>
            {/if}
            {@render disconnectDialog(
              'ListenBrainz',
              'token',
              lbDisconnecting,
              lbSaving || lbTesting,
              handleListenBrainzDisconnect
            )}
          </div>
        {/if}
      </div>

      {#if !status.listenBrainzConnected || lbEditing}
        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          {#if admin}
            <div class="flex flex-col gap-1">
              <label for="lb-server-url" class="text-subheadline text-muted-foreground md:text-xs">
                Server URL
              </label>
              <Input
                id="lb-server-url"
                type="url"
                class="font-mono text-xs md:text-xs"
                placeholder={DEFAULT_LB_URL}
                bind:value={lbBaseUrl}
                oninput={() => (lbFeedback = null)}
                aria-invalid={lbHasError ? true : undefined}
                aria-describedby={lbHasError ? LB_FEEDBACK_ERROR_ID : undefined}
                busy={lbSaving || lbTesting}
              />
            </div>
          {/if}
          <div class="flex flex-col gap-1">
            <label for="lb-user-token" class="text-subheadline text-muted-foreground md:text-xs">
              User token
            </label>
            <Input
              id="lb-user-token"
              type="password"
              class="font-mono text-xs md:text-xs"
              autocomplete="off"
              placeholder={
                status.listenBrainzConnected
                  ? 'Token saved — paste to replace'
                  : 'Paste ListenBrainz user token'
              }
              bind:value={lbToken}
              oninput={() => (lbFeedback = null)}
              aria-invalid={lbHasError ? true : undefined}
              aria-describedby={lbHasError ? LB_FEEDBACK_ERROR_ID : undefined}
              busy={lbSaving || lbTesting}
            />
          </div>
        </div>
      {/if}

      {#if lbFeedback}
        <StatusLine id={lbHasError ? LB_FEEDBACK_ERROR_ID : undefined} tone={lbFeedback.tone}>
          {lbFeedback.message}
        </StatusLine>
      {/if}

      {#if !status.listenBrainzConnected || lbEditing}
        <div class="flex items-center justify-end gap-2 pt-0.5">
          {#if status.listenBrainzConnected}
            <Button
              variant="ghost"
              size="sm"
              class="h-9 rounded-full px-3.5 md:h-8"
              srContext="for ListenBrainz"
              onclick={handleListenBrainzCancelEdit}
              disabled={lbSaving || lbTesting}
            >
              Cancel
            </Button>
          {/if}
          <Button
            variant="outline"
            size="sm"
            class="h-9 rounded-full px-4 md:h-8"
            srContext="for ListenBrainz"
            onclick={handleListenBrainzTest}
            busy={lbTesting}
            disabled={lbSaving || (!lbToken.trim() && !status.listenBrainzConnected)}
          >
            {#if lbTesting}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Test
          </Button>
          <Button
            size="sm"
            class="h-9 rounded-lg px-4 md:h-8"
            srContext="for ListenBrainz"
            onclick={handleListenBrainzSave}
            busy={lbSaving}
            disabled={lbTesting || (!lbToken.trim() && !status.listenBrainzConnected)}
          >
            {#if lbSaving}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Save
          </Button>
        </div>
      {/if}
    </div>

    <SwitchRow
      label="Send Now Playing updates"
      sublabel="Update your active track when playback starts"
      checked={status.sendNowPlaying}
      busy={prefsBusy}
      onCheckedChange={handleToggleNowPlaying}
    />

    <div
      data-slot="grouped-list-row"
      class="after:bg-separator relative flex flex-col gap-2.5 px-4 py-3.5 after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) last:after:hidden"
    >
      <div class="flex items-center justify-between gap-3">
        <span class="text-body text-foreground font-medium md:text-sm">Delivery queue</span>
        <div class="flex shrink-0 items-center gap-2">
          {#if status.queue.failedCount > 0}
            <span
              class="bg-warning/15 text-warning-text inline-flex items-center rounded-full px-2.5 py-0.5 text-xs font-medium tabular-nums"
            >
              {queueValue}
            </span>
          {:else}
            <span class="text-subheadline text-muted-foreground tabular-nums md:text-xs">
              {queueValue}
            </span>
          {/if}
          <Button
            variant="secondary"
            size="icon"
            class="size-8 rounded-full pointer-coarse:size-11"
            aria-label="Refresh delivery queue"
            onclick={handleRefreshQueue}
            disabled={queueAction !== null}
          >
            <RefreshCw
              class={queueAction === 'refresh' ? 'size-3.5 animate-spin' : 'size-3.5'}
              aria-hidden="true"
            />
          </Button>
        </div>
      </div>

      {#if status.queue.lastError}
        <p class="text-subheadline text-muted-foreground md:text-xs">
          Last error: {status.queue.lastError}
        </p>
      {/if}

      {#if status.queue.failedCount > 0}
        <div class="flex items-center gap-2 pt-0.5">
          <Button
            variant="outline"
            size="sm"
            class="h-8 rounded-full px-3.5"
            onclick={handleRetryFailed}
            busy={queueAction === 'retry'}
            disabled={queueAction !== null && queueAction !== 'retry'}
          >
            {#if queueAction === 'retry'}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Retry failed
          </Button>
          <Button
            variant="ghost"
            size="sm"
            class="text-muted-foreground hover:text-foreground h-8 rounded-full px-3.5"
            onclick={handleClearFailed}
            busy={queueAction === 'clear'}
            disabled={queueAction !== null && queueAction !== 'clear'}
          >
            {#if queueAction === 'clear'}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Clear failed
          </Button>
        </div>
      {/if}

      {#if queueFeedback}
        <StatusLine tone={queueFeedback.tone}>{queueFeedback.message}</StatusLine>
      {/if}
    </div>
  {/if}
</GroupedList.Section>

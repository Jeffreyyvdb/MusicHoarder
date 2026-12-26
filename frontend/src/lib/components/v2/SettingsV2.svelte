<script lang="ts">
  import { untrack } from 'svelte';
  import { beforeNavigate, goto } from '$app/navigation';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import { page } from '$app/state';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import { countEnabledProviders } from '#lib/components/settings/provider-order.ts';
  import { COPY_FAILED_MESSAGE, copyText } from '#lib/components/settings/copy-text.ts';
  import {
    resolveSettingsView,
    sectionHref,
    visibleSections,
    type SectionId
  } from '#lib/components/settings/sections.ts';
  import { createSettingsState } from '#lib/components/settings/settings-state.svelte.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { isAdmin, isDemo } from '#lib/auth/capabilities.ts';
  import { toast } from 'svelte-sonner';
  import {
    ArrowDownToLine,
    Check,
    CircleArrowUp,
    CirclePlay,
    Copy,
    FlaskConical,
    FolderInput,
    FolderOutput,
    KeyRound,
    Loader2,
    Radar,
    SlidersHorizontal,
    Sparkles,
    TrendingUp,
    Users
  } from '@lucide/svelte';

  const settingsState = createSettingsState();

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
  const displayName = $derived(user ? user.displayName?.trim() || user.email : '');
  const version = $derived(
    appVersionStore.current ?? (page.data.appVersion as string | null | undefined) ?? null
  );

  const visible = $derived(visibleSections(user, downloadsStore.available));
  // Two panes need room for both. Below this width the section column would be narrower than a
  // phone's (768–1023px with the app sidebar open left it about 330px), so the page stacks
  // instead — the root list, each section pushed over it — as iPadOS Settings does in a narrow
  // window. Measured on the page itself, so a collapsed app sidebar gets the panes back.
  // (Before the first measurement the breakpoint decides; it lands before the first paint.)
  const PANES_MIN_WIDTH = 720;
  let pageWidth = $state(0);
  const stacked = $derived(compact || (pageWidth > 0 && pageWidth < PANES_MIN_WIDTH));
  const view = $derived(resolveSettingsView(page.url, user, stacked, downloadsStore.available));
  const section = $derived(view.section);
  // One person's page under People (?tab=people&person=<id>), pushed over the People list.
  const person = $derived(view.person);
  let personTitle = $state<string | null>(null);
  const canSee = (id: SectionId) => visible.some((s) => s.id === id);
  const labelOf = (id: SectionId) => visible.find((s) => s.id === id)?.label ?? 'Settings';

  // Keep ProvidersSection mounted only after an authorized user opens it, so optimistic toggles
  // and queued writes finish safely if they switch away while a save is in flight.
  let providersActivated = $state(false);
  const providersActive = $derived(section === 'providers' && canSee('providers'));
  const showProvidersShell = $derived(providersActivated || providersActive);
  $effect(() => {
    if (providersActive) providersActivated = true;
  });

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
  let instanceMounted = $state(untrack(() => section === 'instance' && canSee('instance')));
  let instanceDirty = $state(false);
  let instanceStickyBarHeight = $state(0);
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

  $effect(() => {
    const viewport = instanceScrollViewport;
    if (!viewport) return;
    if (instanceDirty && instanceStickyBarHeight > 0) {
      viewport.style.setProperty(
        '--mh-sticky-bar-pad',
        `calc(${instanceStickyBarHeight}px + 0.75rem + 8px)`
      );
    } else {
      viewport.style.setProperty('--mh-sticky-bar-pad', '0px');
    }
    return () => {
      viewport.style.removeProperty('--mh-sticky-bar-pad');
    };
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
  // Stays blank until providerCategories loads when the admin opens Providers.
  const providersValue = $derived.by(() => {
    if (!settingsState.providerCategories) return undefined;
    const { enabled, total } = countEnabledProviders(settingsState.providerCategories);
    return total > 0 ? `${enabled} of ${total}` : undefined;
  });
</script>

<!-- ─────────────────────────────── shared cells ─────────────────────────────── -->

{#snippet loadingSection()}
  <div class="flex items-center justify-center py-16" role="status" aria-label="Loading">
    <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
  </div>
{/snippet}

{#snippet panelLoadError(retry: () => void)}
  <GroupedList.Section>
    <LoadErrorState
      variant="row"
      grouped={false}
      title="Couldn’t load this section"
      retryLabel="Try again"
      onRetry={retry}
    />
  </GroupedList.Section>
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
        sublabel={demo ? 'Demo account' : 'Account, passkeys and devices'}
        {selected}
        chevron={!pane}
        class={['rr-block', selected && PANE_SELECTED]}
        aria-label="Account, {displayName}"
      >
        {#snippet leading()}
          {@render avatar(
            displayName,
            user.email,
            pane ? 'size-9 text-sm' : 'size-12 text-headline'
          )}
        {/snippet}
      </GroupedList.Row>
    </GroupedList.Section>
  {/if}

  {#if canSee('playback') || canSee('preferences') || canSee('downloads')}
    <GroupedList.Section>
      {@render row('playback', CirclePlay)}
      {@render row('preferences', SlidersHorizontal)}
      {@render row('downloads', ArrowDownToLine)}
    </GroupedList.Section>
  {/if}

  <!-- Section headers are <h2>s under the nav bar's <h1> (VoiceOver's rotor jumps between them on
       a page that runs to 2000px on a phone) — except in the desktop pane list, which is
       navigation (a <nav> landmark) and must not put "Library" ahead of the page's own <h1>. -->
  {#if canSee('sources') || canSee('providers') || canSee('output')}
    <GroupedList.Section headingLevel={pane ? undefined : 2} header="Library">
      {@render row('sources', FolderInput)}
      {@render row('providers', Radar, providersValue)}
      {@render row('output', FolderOutput)}
    </GroupedList.Section>
  {/if}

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
  {#if canSee('whats-new') || canSee('updates') || canSee('diagnostics')}
    <GroupedList.Section>
      {@render row('whats-new', Sparkles)}
      {@render row('updates', CircleArrowUp, version && !pane ? `v${version}` : undefined)}
      {@render row('diagnostics', FlaskConical)}
    </GroupedList.Section>
  {/if}
{/snippet}

<!-- ──────────────────────────── lightweight sections ────────────────────────── -->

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
      <code
        class="text-subheadline min-w-0 flex-1 py-2 font-mono break-words select-all md:text-xs"
      >
        {UPDATE_CMD}
      </code>
      <!-- 44pt on touch, 32px with a mouse. -->
      <Button
        variant="ghost"
        size="icon"
        class="shrink-0 pointer-coarse:size-11"
        onclick={copyUpdateCommand}
        aria-label={updateCmdCopied ? 'Copied' : 'Copy update command'}
        title="Copy update command"
      >
        {#if updateCmdCopied}
          <Check class="text-primary size-4" aria-hidden="true" />
        {:else}
          <Copy class="size-4" aria-hidden="true" />
        {/if}
      </Button>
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
        class="mh-inline-link mh-inline-link-touch"
      >
        Arcane
      </a>? Add the <code class="bg-muted rounded px-1 font-mono">arcane.stack.auto-update</code> label
      to your compose stack to let it pull and redeploy new releases for you.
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
          <p class="text-body flex min-h-12 items-center px-4 py-2 font-semibold lg:px-5">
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
  <!-- Keep provider saves and their optimistic state alive once activated while other sections are open. -->
  {#if showProvidersShell}
    <div class="min-h-0 min-w-0 flex-1" class:hidden={section !== 'providers'}>
      <ScrollArea class="h-full" viewportClass="overscroll-contain">
        <PageToolbarV2 title={barTitle} back={barBack} {largeTitle} grouped />
        <div class="flex w-full max-w-2xl flex-col gap-8 pt-2 pb-8 md:px-7 md:pt-6">
          <LazyOverlay
            active={providersActive}
            keepMounted={true}
            load={() => import('#lib/components/settings/ProvidersSection.svelte')}
            fallback={loadingSection}
            error={panelLoadError}
          >
            {#snippet children(ProvidersSection)}
              <ProvidersSection {admin} {settingsState} />
            {/snippet}
          </LazyOverlay>
        </div>
      </ScrollArea>
    </div>
  {/if}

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
          <LazyOverlay
            active={section === 'instance'}
            keepMounted={true}
            load={() => import('#lib/components/settings/InstanceSettingsCard.svelte')}
            fallback={loadingSection}
            error={panelLoadError}
          >
            {#snippet children(InstanceSettingsCard)}
              <InstanceSettingsCard
                bind:this={instanceCard}
                active={section === 'instance'}
                bind:dirty={instanceDirty}
                bind:stickyBarHeight={instanceStickyBarHeight}
                onSaved={() => void settingsState.refreshProviderModules()}
              />
            {/snippet}
          </LazyOverlay>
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
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/AccountSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(AccountSection)}
                <!-- rr-block: names and email addresses, never in a session recording (Analytics.svelte). -->
                <div class="rr-block flex flex-col gap-8">
                  <AccountSection {admin} {demo} {settingsState} />
                </div>
              {/snippet}
            </LazyOverlay>
          {:else if section === 'playback'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/PlaybackSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(PlaybackSection)}
                <PlaybackSection />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'preferences'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/PreferencesSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(PreferencesSection)}
                <PreferencesSection {admin} {demo} {settingsState} />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'downloads'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/DownloadsSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(DownloadsSection)}
                <DownloadsSection />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'sources'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/SourcesSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(SourcesSection)}
                <SourcesSection {admin} {settingsState} />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'output'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/OutputSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(OutputSection)}
                <OutputSection {admin} {settingsState} />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'people'}
            {#if admin}
              <LazyOverlay
                active={true}
                keepMounted={false}
                load={() => import('#lib/components/settings/PeopleCard.svelte')}
                fallback={loadingSection}
                error={panelLoadError}
              >
                {#snippet children(PeopleCard)}
                  <div class="rr-block flex flex-col gap-8">
                    <PeopleCard personId={person} bind:title={personTitle} />
                  </div>
                {/snippet}
              </LazyOverlay>
            {:else}
              <GroupedList.Section>
                <GroupedList.Row label="Only an administrator can invite people and share music." />
              </GroupedList.Section>
            {/if}
          {:else if section === 'whats-new'}
            <LazyOverlay
              active={true}
              keepMounted={false}
              load={() => import('#lib/components/settings/WhatsNewSection.svelte')}
              fallback={loadingSection}
              error={panelLoadError}
            >
              {#snippet children(WhatsNewSection)}
                <WhatsNewSection />
              {/snippet}
            </LazyOverlay>
          {:else if section === 'updates'}
            {@render updatesSection()}
          {:else if section === 'diagnostics'}
            {@render diagnosticsSection()}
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

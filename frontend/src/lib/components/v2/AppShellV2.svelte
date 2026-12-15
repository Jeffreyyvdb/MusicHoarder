<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import * as Sidebar from '#lib/components/ui/sidebar/index.ts';
  import SkipLink from '#lib/components/SkipLink.svelte';
  import AppTopBarV2 from '#lib/components/v2/AppTopBarV2.svelte';
  import BottomNavV2 from '#lib/components/v2/BottomNavV2.svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import LibraryOfflineBanner from '#lib/components/LibraryOfflineBanner.svelte';
  import QualityGradingErrorBanner from '#lib/components/QualityGradingErrorBanner.svelte';
  import VersionUpdateBanner from '#lib/components/VersionUpdateBanner.svelte';
  import { beforeNavigate } from '$app/navigation';
  import { isInstalledApp } from '#lib/hooks/viewport-insets.svelte.ts';
  import { backPreviews } from '#lib/navigation/back-preview.ts';
  import { page } from '$app/state';
  import { fetchOverview, type ApiOverview } from '#lib/api-client.ts';
  import { edgeSwipeBack } from '#lib/actions/edge-swipe-back.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { bottomBar } from '#lib/stores/bottom-bar.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { navGroupsFor, surfaceFor } from '#lib/nav.ts';
  import { refreshInboxQueueCounts } from '#lib/stores/nav-badges.svelte.ts';

  type Props = { children: Snippet; topBanner?: Snippet };
  const { children, topBanner }: Props = $props();

  // The three banners report pipeline/grading/update state — owner concerns their endpoints would
  // just 403/empty for anyone else. Demo counts as "anyone else" here even though it keeps the
  // full nav: it has no pipeline stream, no storage, no Add-from-link.
  const isFriend = $derived(!isAdmin(page.data.user));

  const isMobile = new IsMobile();

  // ── warm-ups ───────────────────────────────────────────────────────────────
  // The shell is the one component every app page mounts at every width, so it warms the shared
  // data the chrome reads (this used to live in the sidebar, which no longer mounts on a phone):
  // the songs dataset for everyone — the tab-bar badge, the command palette and the song-detail
  // overlay all resolve against it — and, for admins, the storage snapshot and one overview. The
  // overview is handed to the pipeline store, so the sidebar, the Manage hub and the account panel
  // all read that one copy (the live poll replaces it with fresher ones while a job runs).
  // The pipeline stream only runs while something asks for it (the drawer, the Pipeline page, a
  // running job it has already seen), so a job that was running when the app opened would never
  // light the live dots. The overview says so; attach the stream just long enough to hear from
  // it — from then on the store keeps itself alive while the job runs and idles after it.
  let releaseSeed: (() => void) | null = null;
  function dropSeed() {
    releaseSeed?.();
    releaseSeed = null;
  }
  $effect(() => {
    // untrack: ensureLoaded reads the same loading flags its own fetch writes, and a tracked read
    // would re-run this effect (and its overview call).
    untrack(() => {
      songsStore.ensureLoaded();
      appVersionStore.ensureLoaded();
    });
    if (isFriend) return;
    // Shared with the sidebar footer, the Manage hub and the breakdown dialog: one number.
    untrack(() => storageUsage.ensureLoaded());
    let cancelled = false;
    void fetchOverview()
      .then((result: ApiOverview) => {
        if (cancelled) return;
        pipelineOverlay.seedOverview(result);
        if (result.job?.status === 'running' && !pipelineOverlay.snapshot) {
          releaseSeed = pipelineOverlay.keepLive();
        }
      })
      .catch(() => {
        /* the footer lines and the seed are simply skipped */
      });
    return () => {
      cancelled = true;
      dropSeed();
    };
  });
  $effect(() => {
    if (pipelineOverlay.snapshot) untrack(dropSeed);
  });
  // The library's shared cuts (built songs, the Tracks base, the artist groups) stay computed for
  // the whole session, so opening a page reuses them rather than re-reading every song.
  $effect(() => untrack(() => songsStore.retainViews()));

  // The Inbox badge adds the Duplicate tracks and AI flagged queues to Tag review, and those two
  // figures need requests of their own (nav-badges.svelte.ts). Whoever has an Inbox (admin and
  // demo) fetches them once at start, and again on every entry to and exit from the Inbox — the
  // moments a decision there can have changed them.
  const hasInbox = $derived(navGroupsFor(page.data.user).some((g) => g.id === 'inbox'));
  const inInbox = $derived(page.url.pathname.startsWith('/inbox'));
  let wasInInbox: boolean | null = null;
  $effect(() => {
    if (!hasInbox) return;
    const now = inInbox;
    untrack(() => {
      void refreshInboxQueueCounts(wasInInbox !== null && wasInInbox !== now);
      wasInInbox = now;
    });
  });

  // ── bottom geometry (app.css) ─────────────────────────────────────────────
  // What occupies the bottom of the screen, as data attributes on the Sidebar.Provider wrapper;
  // app.css derives --mh-content-pad and every floating bar's offset from them.
  const drawerOpen = $derived(!isFriend && pipelineOverlay.isOpen);
  const playerState = $derived<'1' | 'minimized' | '0'>(
    playerStore.currentSong && !playerStore.isPanelMounted
      ? playerStore.isMiniPlayerDismissed
        ? 'minimized'
        : '1'
      : '0'
  );

  // A grouped page (a hub, Settings) paints its own background, but the column behind it shows
  // through the safe-area strip and the rubber-band overscroll; match it so neither flashes white.
  const grouped = $derived(surfaceFor(page.url, isMobile.current) === 'grouped');

  // Banner policy: at most ONE banner renders at a time — offline (pipeline is
  // actually paused) outranks the grading error, which outranks the update
  // notice. Each banner reports its underlying state up; lower priorities are
  // suppressed while a higher one is visible.
  let offlineVisible = $state(false);
  let sidebarOpen = $state(true);
  let contentEl = $state<HTMLElement | null>(null);
  beforeNavigate(({ from, shallow, willUnload }) => {
    if (from && !shallow && !willUnload && contentEl && isMobile.current && isInstalledApp())
      backPreviews.capture(from.url.href, contentEl);
  });
  $effect(() => () => backPreviews.clear());
  let gradingErrorVisible = $state(false);
</script>

<Sidebar.Provider
  bind:open={sidebarOpen}
  style={bottomBar.height ? `--mh-bar-h: ${bottomBar.height}px` : ''}
  data-mh-bar={bottomBar.kind}
  data-mh-player={playerState}
  data-mh-drawer={drawerOpen ? '1' : '0'}
>
  <!-- Skip link: the first Tab stop on every page, hidden until focused. Without it a keyboard
       user walked ~30 sidebar and top-bar stops before reaching any page content. -->
  <SkipLink targetId="mh-content" target={contentEl} />
  <LazyOverlay
    active={!isMobile.current}
    keepMounted={true}
    load={() => import('#lib/components/v2/AppSidebarV2.svelte')}
  >
    {#snippet fallback()}
      {#if sidebarOpen}
        <div
          aria-hidden="true"
          data-slot="sidebar-gap"
          class="relative hidden w-(--sidebar-width) shrink-0 bg-transparent md:block"
        ></div>
      {/if}
    {/snippet}
  </LazyOverlay>
  <!-- On compact the global top bar is gone (each page's nav bar replaces it), so the column owns
       the top safe-area inset once: 0 in the installed app with its `default` status bar, needed
       in fullscreen and landscape. The md+ top bar pads it itself. -->
  <Sidebar.Inset
    class={cn(
      'h-svh min-w-0 max-md:pt-[env(safe-area-inset-top)]',
      grouped ? 'bg-background-grouped' : 'bg-background',
      drawerOpen && 'md:pb-[340px]'
    )}
  >
    <AppTopBarV2 />
    {@render topBanner?.()}
    {#if !isFriend}
      <LibraryOfflineBanner bind:visible={offlineVisible} />
      <QualityGradingErrorBanner bind:visible={gradingErrorVisible} suppressed={offlineVisible} />
      <VersionUpdateBanner suppressed={offlineVisible || gradingErrorVisible} />
    {/if}
    <!-- Page content scrolls *behind* the floating tab bar and MiniPlayer so the glass reveals
         moving content. The clearance they need is --mh-content-pad (app.css, derived from the
         data attributes on the provider above); every scroll viewport consumes it as trailing
         padding so the last items still clear the chrome. The edge-swipe-back gesture (installed
         app only) moves this column, so it is the content root. -->
    <div class="relative isolate flex min-h-0 flex-1 flex-col overflow-hidden bg-inherit">
      <main
        bind:this={contentEl}
        id="mh-content"
        tabindex="-1"
        data-mh-content
        use:edgeSwipeBack
        class="flex min-h-0 flex-1 flex-col overflow-hidden focus-visible:outline-hidden"
      >
        {@render children()}
      </main>
    </div>
  </Sidebar.Inset>
  <!-- The global Now Playing / song-detail overlay: a portaled full-screen dialog, opened from the
       MiniPlayer, track rows, the command palette and Cmd/Ctrl+I — never via navigation. Mounted
       inside the provider only for its context. -->
  <LazyOverlay
    active={songDetail.isOpen}
    load={() => import('#lib/components/v2/SongDetailHost.svelte')}
    onError={() => songDetail.close()}
  />
  <!-- Storage breakdown, opened from the sidebar footer, the Manage hub and the account panel. -->
  {#if !isFriend}
    <LazyOverlay
      active={storageUsage.dialogOpen}
      load={() => import('#lib/components/v2/StorageBreakdownDialog.svelte')}
      onError={() => (storageUsage.dialogOpen = false)}
    />
  {/if}
  <BottomNavV2 />
  <!-- MiniPlayer is the global playback UI; it hides itself while Now Playing is open. Its audio
       element is owned by the store (not the DOM), so playback survives re-renders, navigation
       and resize. It positions from the same geometry vars as the tab bar. -->
  <LazyOverlay
    active={Boolean(playerStore.currentSong)}
    keepMounted={true}
    load={() => import('#lib/components/MiniPlayer.svelte')}
  />
</Sidebar.Provider>

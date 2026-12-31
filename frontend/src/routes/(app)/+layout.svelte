<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { afterNavigate, beforeNavigate, goto, invalidate } from '$app/navigation';
  import { page } from '$app/state';
  import { toast } from 'svelte-sonner';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import AppShellV2 from '#lib/components/v2/AppShellV2.svelte';
  import {
    loadAccountSheet,
    loadAddFromUrlDialog,
    loadCommandPalette,
    loadRowActionSheet,
    loadToaster,
    loadUploadAudioDialog,
    prefetchViews,
    whenIdle
  } from '#lib/lazy-views.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { importListDialog } from '#lib/stores/import-list-dialog.svelte.ts';
  import { uploadAudioDialog } from '#lib/stores/upload-audio-dialog.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { offlineSync, watchOfflineLibrary } from '#lib/stores/offline-sync.svelte.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { chatStore } from '#lib/stores/chat.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { signOutPrompt } from '#lib/stores/sign-out-prompt.svelte.ts';
  import { sendTo } from '#lib/stores/send-to.svelte.ts';
  import { shareSheet } from '#lib/stores/share-sheet.svelte.ts';
  import { readPendingShare, toSearchParams } from '#lib/chat/pending-share.ts';
  import { setAppBadge, syncPush } from '#lib/push/web-push.ts';
  import { initPlayer, playerStore } from '#lib/stores/player.svelte.ts';
  import { playbackSync } from '#lib/stores/playback-sync.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { commandPalette } from '#lib/stores/command-palette.svelte.ts';
  import { shortcutHelp } from '#lib/stores/shortcut-help.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { appVersionStore } from '#lib/stores/app-version.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { themeSurface } from '#lib/stores/theme-surface.svelte.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { isInboxHub, isPathAllowedFor, resolveNav } from '#lib/nav.ts';
  import { canTogglePlaybackWithSpace, resolveGlobalPlaybackShortcut } from '#lib/keyboard.ts';
  import { can, canRequestMusic, isAdmin, isDemo } from '#lib/auth/capabilities.ts';
  import { createSessionWatch, SESSION_DEPENDENCY } from '#lib/auth/session-watch.ts';
  import { fetchCurrentUser } from '#lib/api/auth.ts';
  import { fetchSettings } from '#lib/api/settings.ts';
  import { shouldAskAboutAutoSync } from '#lib/lyrics/auto-sync-choice.ts';
  import { findModelContext } from '#lib/webmcp/model-context.ts';
  import { setLoopingContext } from '#lib/looping.svelte.ts';
  import { isInstalledApp } from '#lib/hooks/viewport-insets.svelte.ts';
  import { nativePlatform } from '#lib/native/shell.ts';
  import { canOpenOfflineDownloads, openOfflineDownloads } from '#lib/native/downloads.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { onPushOpened } from '#lib/native/push.ts';
  import { watchNativeSkips } from '#lib/native/skips.ts';
  import { startSkipOutbox } from '#lib/skip-outbox.ts';
  import { runLaunchAction } from '#lib/native/widget-actions.ts';
  import {
    buildShelf,
    onLaunchAction,
    publishShelf,
    widgetsAvailable
  } from '#lib/native/widgets.ts';

  type Props = { children: Snippet };
  const { children }: Props = $props();

  // Non-admins browse the SAME Listen routes and components. There is no data-layer switch any
  // more: the ordinary endpoints already return their own rows plus whatever was shared with
  // them. This flag only hides administration chrome that would render empty or 403.
  const isFriendSession = $derived(!isAdmin(page.data.user));
  const canRequest = $derived(canRequestMusic(page.data.user));

  const WIDGET_SHELF_DELAY_MS = 5000;

  const isMobile = new IsMobile();

  // Bottom on a phone inside the app shell; top on md+. Now Playing (the media claim) keeps them at
  // the top too: its transport and action row fill the bottom of the screen, where the shell's
  // clearance would put a toast right over them.
  const toastPosition = $derived(
    isMobile.current && !themeSurface.media ? 'bottom-center' : 'top-center'
  );
  // Over Now Playing on a phone a top toast would sit on its top bar (grabber, ⌄, the song and ⋯:
  // 12px + 56px, TrackPanel's topBar), and the ⋯ menu was out of reach until it timed out. There it
  // starts below the bar instead, over the art or lyrics.
  const toastMobileTop = $derived(
    themeSurface.media
      ? 'calc(76px + env(safe-area-inset-top))'
      : 'calc(16px + env(safe-area-inset-top))'
  );

  // The toaster is not part of the first paint, so it loads once the page is idle. A toast raised
  // before that waits in svelte-sonner's own list and shows when the toaster mounts. On a phone the
  // bottom sheets come along, so a menu still opens when the connection has gone by then.
  let toasterWanted = $state(false);
  $effect(() =>
    whenIdle(() => {
      toasterWanted = true;
      if (isMobile.current) prefetchViews(loadRowActionSheet, loadAccountSheet);
    })
  );

  // The (app) group is ssr=false and the pages render their content through shared
  // components, so set the browser-tab title here in one place rather than in every
  // +page.svelte. Taken from the shared nav, so the tab always reads the same label
  // the sidebar highlights — a hand-kept map here used to miss routes silently
  // (/playlists had no entry and its tab just read "MusicHoarder").
  //
  // A drill-in leads with the thing on screen — "Nightswim · Albums · MusicHoarder" — because
  // SvelteKit's route announcer reads this title on every navigation, and VoiceOver saying
  // "Albums" as an album opens names the wrong page. The name is the one the page recorded for its
  // Back label (tabMemory.setTitle), else what the URL names directly.
  const sectionLabel = $derived.by(() => {
    // A track page belongs to the Listen group but is not one of its items.
    if (page.url.pathname.startsWith('/track/')) return 'Timeline';
    // A bare /inbox is the list of queues on a phone (InboxV2 renders the hub there), not Tag
    // review — which is what resolveNav answers, because a desktop opens on the first queue.
    if (isMobile.current && isInboxHub(page.url)) return 'Inbox';
    const match = resolveNav(page.url);
    return match?.item?.label ?? match?.group.label ?? null;
  });
  const pageName = $derived.by(() => {
    const own = tabMemory.titleOf(page.url);
    if (own) return own;
    const params = page.url.searchParams;
    if (page.url.pathname === '/library') {
      const album = params.get('album');
      if (album) return songsStore.albums.find((a) => a.key === album)?.title ?? null;
      return params.get('artist')?.trim() || null;
    }
    const track = /^\/track\/(\d+)/.exec(page.url.pathname);
    if (track) return songsStore.songsById.get(Number(track[1]))?.title ?? null;
    return null;
  });
  const pageTitle = $derived(
    [pageName !== sectionLabel ? pageName : null, sectionLabel, 'MusicHoarder']
      .filter(Boolean)
      .join(' · ')
  );

  // Per-tab navigation stacks (tab-memory): every completed navigation is folded into the stack
  // of the tab that owns it, which is what the tab bar and each nav bar's Back read. The scroll
  // position is taken on the way out, because this app scrolls inside its pages and SvelteKit
  // only restores the window's. Keyed per account; record() loads the right one itself, init()
  // just does it before the first navigation lands.
  $effect(() => tabMemory.init(page.data.user?.id));

  beforeNavigate(({ from, shallow, type }) => {
    if (shallow && type === 'goto') return;
    if (from) tabMemory.captureScroll(from.url);
  });

  // The session is checked once when the document loads, not on every navigation (that made each
  // tap wait on a server round trip — see +layout.server.ts). Navigations still prompt a check, in
  // the background and at most once a minute: a 401 re-runs the server gate, which clears the
  // cookie and sends you to /login; a session that now belongs to another account (switched in
  // another tab) hard-reloads, because the module singletons must not outlive an identity change.
  const sessionWatch = createSessionWatch({
    userId: () => page.data.user?.id,
    check: fetchCurrentUser,
    onSignedOut: () => void invalidate(SESSION_DEPENDENCY),
    onSwitched: () => location.reload()
  });
  afterNavigate((nav) => {
    if (nav.shallow && nav.type === 'goto') return;

    tabMemory.record(nav, page.data.user);
    if (!offlineStore.active) sessionWatch.poke();
  });

  const SEEK_STEP_SECONDS = 10;
  const VOLUME_STEP = 0.05;

  // Space plays and pauses, as it does in every media app — but only when nothing else claims the
  // key (shared guard in `#lib/keyboard.ts`). Scrolling the page with Space is given up only while
  // something is loaded to play.
  function spaceTogglesPlayback(e: KeyboardEvent): boolean {
    return playerStore.currentSong != null && canTogglePlaybackWithSpace(e);
  }

  // Global Cmd/Ctrl+K opens the "search everywhere" command palette; Cmd/Ctrl+I
  // toggles the song-detail overlay for the now-playing track (mirrors the nav
  // sidebar's Cmd/Ctrl+B, which is desktop-only). Single-key playback shortcuts,
  // Shift+Arrow volume steps, `/` search, and `?` / `Cmd/Ctrl+/` shortcut help
  // are resolved via `resolveGlobalPlaybackShortcut`.
  $effect(() => {
    function onKeydown(e: KeyboardEvent) {
      if (e.metaKey || e.ctrlKey) {
        // With Shift or Alt these are the browser's own (its developer tools, for one).
        const key = e.shiftKey || e.altKey ? null : e.key.toLowerCase();
        if (key === 'k') {
          e.preventDefault();
          commandPalette.toggle();
          return;
        }
        if (key === 'i') {
          e.preventDefault();
          songDetail.toggle();
          return;
        }
      }
      if (spaceTogglesPlayback(e)) {
        e.preventDefault();
        playerStore.togglePlay();
        return;
      }

      const action = resolveGlobalPlaybackShortcut(e);
      if (!action) return;

      switch (action) {
        case 'nextTrack':
          if (!playerStore.hasNext) return;
          e.preventDefault();
          playerStore.playNext();
          break;
        case 'previousTrack':
          if (!playerStore.hasPrevious) return;
          e.preventDefault();
          playerStore.playPrevious();
          break;
        case 'seekBackward':
        case 'seekForward': {
          const max = playerStore.duration;
          if (playerStore.currentSong == null || !Number.isFinite(max) || max <= 0) return;
          e.preventDefault();
          const delta = action === 'seekForward' ? SEEK_STEP_SECONDS : -SEEK_STEP_SECONDS;
          const target = Math.max(0, Math.min(max, playerStore.currentTime + delta));
          playerStore.seek(target);
          break;
        }
        case 'volumeUp':
        case 'volumeDown': {
          if (!playerStore.speedAdjustable) return;
          e.preventDefault();
          const delta = action === 'volumeUp' ? VOLUME_STEP : -VOLUME_STEP;
          const nextVolume = Math.round((playerStore.volume + delta) * 100) / 100;
          playerStore.setVolume(nextVolume);
          break;
        }
        case 'toggleMute':
          if (!playerStore.speedAdjustable) return;
          e.preventDefault();
          playerStore.toggleMute();
          break;
        case 'toggleShuffle':
          if (!playerStore.shuffleAvailable) return;
          e.preventDefault();
          playerStore.toggleShuffle();
          break;
        case 'cycleRepeat':
          if (!playerStore.repeatAvailable) return;
          e.preventDefault();
          playerStore.cycleRepeat();
          break;
        case 'openSearch':
          e.preventDefault();
          commandPalette.setOpen(true);
          break;
        case 'toggleShortcutHelp':
          e.preventDefault();
          shortcutHelp.toggle();
          break;
      }
    }
    window.addEventListener('keydown', onKeydown);
    return () => window.removeEventListener('keydown', onKeydown);
  });

  // Subscribe to the pipeline progress stream while the layout is mounted so the
  // header/sidebar can pulse during running jobs even with the drawer closed.
  // Friends have no pipeline — skip the SSE subscription entirely.
  $effect(() => {
    if (!isFriendSession && !offlineStore.active) return pipelineOverlay.mount();
  });

  // Before the player starts: its restored queue tells the app shell's device which songs to
  // record skips for, and only once the account is named here.
  const skipAccount = $derived(
    !isDemo(page.data.user) && can(page.data.user, 'TrackListening')
      ? (page.data.user?.id ?? null)
      : null
  );
  $effect(() => {
    if (!skipAccount || offlineStore.active) return;
    const stopOutbox = startSkipOutbox(skipAccount);
    const stopNative = watchNativeSkips();
    return () => {
      stopNative();
      stopOutbox();
    };
  });

  // The player owns its audio element in JS (not the DOM), so warm it up once for
  // the session — it then survives every re-render and navigation. Handing it the
  // account id also brings back the queue a reload interrupted; the store keys the
  // snapshot on it so an account switch (always a hard reload) starts clean.
  //
  // The account's playback session (one per account, shared by its devices) starts first, so the
  // reload restore can wait for its first snapshot before resuming on its own. Both are idempotent
  // per account; the session never starts for the demo account.
  $effect(() => {
    const user = page.data.user;
    if (offlineStore.active) playbackSync.stop();
    else playbackSync.start(user);
    initPlayer(user?.id);
  });
  // The music kept on this phone belongs to an account (iPhone app only).
  $effect(() => {
    const user = page.data.user;
    if (!user || offlineStore.bundled) return;
    if (offlineStore.supported) return watchOfflineLibrary(user);
    void downloadsStore.open(user.id);
  });
  // An account parked beside this one may have been deleted: its songs leave this phone.
  const downloadsAccount = $derived(offlineStore.bundled ? null : (page.data.user?.id ?? null));
  $effect(() => {
    const id = downloadsAccount;
    if (!id || !nativePlatform()) return;
    void import('#lib/auth/deleted-accounts.ts').then((m) => m.removeDeletedAccounts(id));
  });
  $effect(() => {
    if (offlineStore.active) offlineStore.updateReady(downloadsStore.library);
  });
  $effect(() => {
    if (downloadsStore.available) playerStore.reconcileOfflineQueue();
  });
  // Leaving the app shell (signing out, the share page) closes the stream and unplugs the player.
  $effect(() => () => playbackSync.stop());

  // WebMCP: the account's tools for an agent in the browser (search, play, playlists, and the
  // Inbox for an admin). Nothing happens in a browser without the API. The tools go away when the
  // account changes or the shell unmounts, so an agent never holds another account's tools.
  $effect(() => {
    const user = page.data.user;
    if (!user || !findModelContext()) return;
    let cancelled = false;
    let cleanup: (() => void) | null = null;
    void import('#lib/webmcp/install.ts')
      .then(({ installWebMcp }) => {
        if (cancelled) return;
        cleanup = installWebMcp(user);
      })
      .catch(() => {
        /* WebMCP is optional; a failed chunk load should not disrupt the app */
      });
    return () => {
      cancelled = true;
      cleanup?.();
    };
  });

  // Looping, the problem reporter (#lib/looping.svelte.ts): what a report needs beyond the page —
  // which account, which build (the API version carries the commit), whether it came from the
  // app shell, and what was playing. Read when a report is sent; no email or name leaves here.
  $effect(() => {
    const offAccount = setLoopingContext('account', () => {
      const user = page.data.user;
      return user ? { id: user.id, role: user.role, isAdmin: isAdmin(user) } : null;
    });
    const offClient = setLoopingContext('client', () => ({
      version: appVersionStore.current ?? page.data.appVersion ?? null,
      shell: nativePlatform() ?? (isInstalledApp() ? 'installed-web-app' : 'browser')
    }));
    const offPlayer = setLoopingContext('player', () => ({
      songId: playerStore.currentSong?.id ?? null,
      isPlaying: playerStore.isPlaying
    }));
    return () => {
      offAccount();
      offClient();
      offPlayer();
    };
  });

  // Home Screen widgets (app shell only). A tap on one reaches the page as a launch action, never
  // as a URL, and a path is followed only where this account may go.
  $effect(() => {
    if (!widgetsAvailable()) return;
    const user = page.data.user;
    let cancelWait = () => {};
    const stop = onLaunchAction(
      (action) => {
        cancelWait();
        cancelWait = runLaunchAction(action, {
          loadedSongId: () => playerStore.currentSong?.id ?? null,
          isPlaying: () => playerStore.isPlaying,
          openNowPlaying: (id) => songDetail.open(id),
          play: () => playerStore.togglePlay(),
          open: (path) => void goto(path)
        });
      },
      (pathname) => isPathAllowedFor(pathname, user)
    );
    return () => {
      stop();
      cancelWait();
    };
  });

  // The Last played widget's shelf, once the library is loaded and a while after each counted
  // play. The sort runs in the timer, never in a play's own task, and
  // publishShelf drops an unchanged shelf. Never for the demo account, whose library is shared.
  $effect(() => {
    if (offlineStore.active || !widgetsAvailable() || isDemo(page.data.user)) return;
    const albums = songsStore.albums;
    void songsStore.playsShown;
    if (albums.length === 0) return;
    const timer = setTimeout(
      () =>
        publishShelf(
          buildShelf(albums, (s) => songsStore.playStatsOf(s).lastPlayedAtUtc, location.origin)
        ),
      WIDGET_SHELF_DELAY_MS
    );
    return () => clearTimeout(timer);
  });

  // Chat: the account's conversations over the chat stream (the Chats badge, the list), and this
  // device's notification registration kept current when the account turned notifications on.
  // Neither runs for the demo account (chat is off for it), and the iOS app has no Chats.
  $effect(() => {
    const user = page.data.user;
    if (offlineStore.active) return;
    if (offersChats()) chatStore.start(user);
    void syncPush(isDemo(user) ? null : user?.id);
  });
  $effect(() => () => chatStore.stop());
  // The installed app's icon carries the unread count, like any messaging app's.
  $effect(() => {
    if (!offersChats()) setAppBadge(0);
    else if (chatStore.loaded) setAppBadge(chatStore.unreadTotal);
  });

  // A notification tapped while the app is open: the service worker asks this page to go there,
  // so the move is a client-side navigation and whatever is playing keeps playing.
  $effect(() => {
    if (!('serviceWorker' in navigator)) return;
    const onMessage = (event: MessageEvent) => {
      const data = event.data as { type?: string; url?: string } | null;
      if (
        data?.type === 'mh:navigate' &&
        typeof data.url === 'string' &&
        data.url.startsWith('/')
      ) {
        void goto(data.url);
      }
    };
    navigator.serviceWorker.addEventListener('message', onMessage);
    return () => navigator.serviceWorker.removeEventListener('message', onMessage);
  });
  // The same in the iPhone app, which has no service worker: the app keeps what was tapped until
  // this page asks for it, so a tap that started the app is followed too.
  $effect(() => {
    const user = page.data.user;
    return onPushOpened(
      (path) => void goto(path),
      (pathname) => isPathAllowedFor(pathname, user)
    );
  });

  // Something shared into the app while signed out (the share sheet → /share-target → sign-in)
  // comes back once someone is signed in. Once, when the shell mounts: the share page takes the
  // stored share as it opens, so this never pulls anyone back to it.
  $effect(() => {
    untrack(() => {
      if (!offersChats()) return;
      const pending = readPendingShare();
      if (pending && !page.url.pathname.startsWith('/chats/share'))
        void goto(`/chats/share?${toSearchParams(pending)}`);
    });
  });

  // Mid-session offline switch (iPhone app with Downloads.openOffline): when connectivity drops
  // after the web app has already loaded, offer a one-tap switch to the bundled offline Downloads
  // view without stopping active audio. Automatically dismissed when connectivity returns.
  let isOffline = $state(typeof navigator !== 'undefined' && navigator.onLine === false);
  let openingOffline = $state(false);
  const canSwitchOffline = canOpenOfflineDownloads();
  const showOfflineDownloadsBanner = $derived(
    offlineStore.active ||
      (isOffline &&
        downloadsStore.available &&
        !offlineStore.supported &&
        canSwitchOffline &&
        downloadsStore.hasReady)
  );
  $effect(() => {
    if (!showOfflineDownloadsBanner) return;
    liveAnnouncer.announce('You’re offline. Play your downloaded music without a connection.', {
      politeness: 'polite',
      channel: 'banner-offline-downloads'
    });
  });
  $effect(() => {
    if (offlineStore.supported || !downloadsStore.available || !canSwitchOffline) return;
    isOffline = !navigator.onLine;
    const onOffline = () => {
      isOffline = true;
    };
    const onOnline = () => {
      isOffline = false;
    };
    window.addEventListener('offline', onOffline);
    window.addEventListener('online', onOnline);
    return () => {
      window.removeEventListener('offline', onOffline);
      window.removeEventListener('online', onOnline);
    };
  });
  async function handleOpenOfflineDownloads(): Promise<void> {
    if (openingOffline) return;
    openingOffline = true;
    try {
      const opened = await openOfflineDownloads();
      if (!opened) {
        toast.error('Couldn’t open your downloads');
      }
    } catch {
      toast.error('Couldn’t open your downloads');
    } finally {
      openingOffline = false;
    }
  }

  const drawerOpen = $derived(pipelineOverlay.isOpen);

  // Global drag-and-drop overlay for users who can request/upload music: dragging local audio
  // files onto any authenticated page reveals a full-screen drop target and opens the upload sheet
  // with those files queued immediately.
  let fileDragActive = $state(false);
  $effect(() => {
    if (isFriendSession) {
      fileDragActive = false;
      return;
    }
    let dragDepth = 0;
    const hasFiles = (e: DragEvent): boolean => Boolean(e.dataTransfer?.types.includes('Files'));

    function onDragEnter(e: DragEvent): void {
      if (!hasFiles(e)) return;
      e.preventDefault();
      dragDepth += 1;
      if (!uploadAudioDialog.isOpen) {
        fileDragActive = true;
      }
    }

    function onDragOver(e: DragEvent): void {
      if (!hasFiles(e)) return;
      e.preventDefault();
    }

    function onDragLeave(e: DragEvent): void {
      if (!hasFiles(e)) return;
      dragDepth = Math.max(0, dragDepth - 1);
      if (dragDepth === 0) {
        fileDragActive = false;
      }
    }

    function onDrop(e: DragEvent): void {
      if (!hasFiles(e)) return;
      e.preventDefault();
      dragDepth = 0;
      fileDragActive = false;
      const files = e.dataTransfer?.files ? [...e.dataTransfer.files] : [];
      if (files.length > 0) {
        uploadAudioDialog.open({ initialFiles: files });
      }
    }

    window.addEventListener('dragenter', onDragEnter);
    window.addEventListener('dragover', onDragOver);
    window.addEventListener('dragleave', onDragLeave);
    window.addEventListener('drop', onDrop);
    return () => {
      window.removeEventListener('dragenter', onDragEnter);
      window.removeEventListener('dragover', onDragOver);
      window.removeEventListener('dragleave', onDragLeave);
      window.removeEventListener('drop', onDrop);
      fileDragActive = false;
    };
  });

  // One-time admin prompt for background AI-timed lyrics. Checked after the library's cold load
  // settles so the prompt dialog (and AlertDialog) only downloads when the server actually needs
  // an answer.
  const AUTO_SYNC_ASK_DELAY_MS = 2000;
  let askAboutAutoSync = $state(false);
  $effect(() => {
    if (isFriendSession || offlineStore.active) return;
    let cancelled = false;
    const timer = setTimeout(() => {
      // eslint-disable-next-line local/no-silent-fetch-catch -- optional prompt check; skip silently on error
      fetchSettings()
        .then((settings) => {
          if (!cancelled && shouldAskAboutAutoSync(settings.lyricsTranscription)) {
            askAboutAutoSync = true;
          }
        })
        .catch(() => {});
    }, AUTO_SYNC_ASK_DELAY_MS);
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  });
</script>

<svelte:head>
  <title>{pageTitle}</title>
</svelte:head>

<!-- Top offsets are the library defaults plus the status-bar inset an installed (home-screen) app
     draws under; in a browser tab the inset is 0. On a phone inside the app, toasts rise from the
     bottom instead, just above the tab bar / decision toolbar and the MiniPlayer
     (`--mh-toast-bottom`, app.css): a top toast covered the nav bar's Back, chevrons and More for
     seconds after every Accept or merge. Sonner switches to its own mobile offsets below 600px,
     so the bottom offset is given at both widths. -->
<LazyOverlay active={toasterWanted} load={loadToaster} onError={() => {}} errorMessage={null}>
  {#snippet children(Toaster)}
    <Toaster
      position={toastPosition}
      richColors
      closeButton
      offset={{ top: 'calc(24px + env(safe-area-inset-top))', bottom: 'var(--mh-toast-bottom)' }}
      mobileOffset={{ top: toastMobileTop, bottom: 'var(--mh-toast-bottom)' }}
    />
  {/snippet}
</LazyOverlay>

<AppShellV2>
  {#snippet topBanner()}
    {#if showOfflineDownloadsBanner}
      <div
        data-mh-banner=""
        class="border-separator text-muted-foreground text-nav flex min-h-9 shrink-0 items-center gap-2.5 border-b px-4 py-1.5 sm:px-7"
      >
        <span class="bg-warning size-1.5 shrink-0 rounded-full" aria-hidden="true"></span>
        <p class="min-w-0 flex-1 truncate">
          <span class="text-foreground font-medium">You’re offline</span>
          <span class="mx-1 hidden sm:inline" aria-hidden="true">—</span>
          <span class="hidden sm:inline">play your downloaded music without a connection.</span>
        </p>
        <button
          type="button"
          disabled={openingOffline || offlineSync.switching}
          onclick={() =>
            offlineStore.bundled
              ? void offlineSync.switchMode(false)
              : void handleOpenOfflineDownloads()
          }
          class="mh-target-min text-primary hover:text-foreground focus-ring shrink-0 font-medium underline underline-offset-3 transition-colors disabled:opacity-60"
        >
          {offlineStore.bundled ? 'Go online' : 'Open Downloads'}
        </button>
      </div>
    {/if}
  {/snippet}
  {@render children()}
</AppShellV2>

<LazyOverlay
  active={commandPalette.open}
  load={loadCommandPalette}
  onError={() => commandPalette.setOpen(false)}
/>
<LazyOverlay
  active={shortcutHelp.open}
  load={() => import('#lib/components/ShortcutHelpDialog.svelte')}
  onError={() => shortcutHelp.setOpen(false)}
>
  {#snippet children(ShortcutHelpDialog)}
    <ShortcutHelpDialog bind:open={() => shortcutHelp.open, (v) => shortcutHelp.setOpen(v)} />
  {/snippet}
</LazyOverlay>
<LazyOverlay
  active={sendTo.open}
  load={() => import('#lib/components/chat/SendToSheet.svelte')}
  onError={() => (sendTo.open = false)}
/>
<LazyOverlay
  active={shareSheet.open}
  load={() => import('#lib/components/shares/ShareSheet.svelte')}
  onError={() => (shareSheet.open = false)}
/>
<LazyOverlay
  active={signOutPrompt.songs !== null}
  load={() => import('#lib/components/v2/SignOutPrompt.svelte')}
  onError={() => signOutPrompt.answer(false)}
/>
{#if canRequest}
  <LazyOverlay
    active={addLinkDialog.isOpen}
    load={loadAddFromUrlDialog}
    onError={() => addLinkDialog.close()}
  />
{/if}
{#if !isFriendSession}
  <LazyOverlay
    active={uploadAudioDialog.isOpen}
    load={loadUploadAudioDialog}
    onError={() => uploadAudioDialog.close()}
  />
  {#if fileDragActive}
    <div
      role="status"
      aria-live="polite"
      class="bg-background/85 pointer-events-none fixed inset-0 z-50 flex items-center justify-center p-6 backdrop-blur-xs"
    >
      <div
        class="border-primary bg-card flex max-w-md flex-col items-center gap-2 rounded-2xl border-2 border-dashed px-8 py-10 text-center shadow-lg"
      >
        <p class="text-headline text-foreground">Drop audio files to upload</p>
        <p class="text-muted-foreground text-sm">
          FLAC, MP3, M4A, OGG, WAV, WMA, AAC, OPUS, or AIFF
        </p>
      </div>
    </div>
  {/if}
{/if}

<LazyOverlay
  active={importListDialog.isOpen}
  load={() => import('#lib/components/v2/PlaylistImportSheet.svelte')}
  onError={() => (importListDialog.isOpen = false)}
/>

{#if !isFriendSession}
  <LazyOverlay
    active={drawerOpen}
    keepMounted={false}
    load={() => import('#lib/components/pipeline/ImportPipelineDrawer.svelte')}
    onError={() => pipelineOverlay.setOpen(false)}
  />
  <LazyOverlay
    active={askAboutAutoSync}
    load={() => import('#lib/components/LyricsAutoSyncPrompt.svelte')}
    onError={() => (askAboutAutoSync = false)}
    errorMessage={null}
  />
{/if}

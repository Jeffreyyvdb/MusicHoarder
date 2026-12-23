<script lang="ts" module>
  /**
   * The download worker's `lastError` is raw provider output (a stderr tail, an exception message).
   * Recognise the failure classes that recur and say, in one sentence, what happened and what to do
   * next; the raw text stays one tap away for anyone who needs it. Order matters: a deferred
   * provider outage ("<provider> unavailable: …") must not read as "video unavailable", and the
   * server-setup and bot-check hints win over the generic classes they often co-occur with.
   */
  type DownloadErrorSummary = { summary: string; next: string | null };

  const DOWNLOAD_ERROR_CLASSES: { test: RegExp; summary: string; next: string | null }[] = [
    {
      test: /^[\w.-]+ unavailable: /i,
      summary: "A download source couldn't be reached, so this track wasn't really tried.",
      next: 'Nothing is wrong with the track.'
    },
    {
      test: /not configured|no download provider|javascript runtime|precondition check failed|read-only file system|out of date/i,
      summary: "The server's downloader needs attention before it can fetch this.",
      next: 'Check the download setup on the server, then retry.'
    },
    {
      test: /not a bot|bot check|confirm you[’']re not/i,
      summary: 'The source asked this server to sign in (a bot check).',
      next: 'Add signed-in browser cookies on the server, then retry.'
    },
    {
      test: /age[- ]?restrict|confirm your age|inappropriate for some users/i,
      summary: 'The source is age-restricted.',
      next: "Retrying won't help without signed-in cookies on the server — or remove it."
    },
    {
      test: /not (?:made this video )?available in your country|geo[- ]?(?:restrict|block)|blocked in your (?:country|region)/i,
      summary: "The source is blocked in this server's region.",
      next: "Retrying from here won't help — remove it."
    },
    {
      test: /private video|video is private/i,
      summary: 'The source video is private.',
      next: 'Remove it, or retry if it is made public.'
    },
    {
      test: /\b429\b|too many requests|rate[- ]?limit|quota/i,
      summary: 'The source is rate-limiting this server.',
      next: 'Nothing is wrong with the track — a later retry usually works.'
    },
    {
      test: /no downloadable audio stream|requested format is not available|only images are available|po[ _]token/i,
      summary: "The source didn't offer a downloadable audio stream to this server.",
      next: 'Nothing is wrong with the track — a later retry usually works.'
    },
    {
      test: /video (?:is )?unavailable|not available|has been removed|been terminated|copyright|no longer available/i,
      summary: 'The source for this track was removed or is unavailable.',
      next: 'Retry later, or remove it.'
    },
    {
      test: /no results|no acceptable|no lossless source|candidates failed|no strictly better|not found|no resolvable/i,
      summary: 'No source had a match for this track.',
      next: 'Retry later, or remove it.'
    },
    {
      test: /timed out|timeout|connection|network|unreachable|reset by peer/i,
      summary: 'The download timed out or lost its connection.',
      next: null
    }
  ];

  function describeDownloadError(raw: string): DownloadErrorSummary {
    for (const c of DOWNLOAD_ERROR_CLASSES) {
      if (c.test.test(raw)) return { summary: c.summary, next: c.next };
    }
    return { summary: 'The download failed.', next: null };
  }
</script>

<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { poll } from '#lib/poll.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import FilterChip from '#lib/components/v2/FilterChip.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import WishlistSourcePickerSheet from '#lib/components/v2/WishlistSourcePickerSheet.svelte';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import {
    activeMenuContainer,
    captureBannerDismissHandoff,
    captureListRemovalHandoff
  } from '#lib/focus-handoff.ts';
  import { cn } from '#lib/utils.ts';
  import { scheduleUndoableToast } from '#lib/undo-toast.ts';
  import { toast } from 'svelte-sonner';
  import {
    Heart,
    Download,
    RotateCw,
    Trash2,
    Loader2,
    AlertCircle,
    CircleCheck,
    ChevronRight,
    Music,
    ListVideo,
    Link2,
    Lock,
    Disc3,
    Ellipsis,
    Search,
    SlidersHorizontal,
    TriangleAlert,
    X
  } from '@lucide/svelte';
  import { page } from '$app/state';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import {
    hasRequestsInFlight,
    hasSourcesSyncing,
    onWishlistActivity,
    watchRequestsInFlight
  } from '#lib/wishlist-progress.ts';
  import {
    albumCompletionSummary,
    fetchWishlist,
    fetchWishlistSources,
    runAlbumCompletion,
    setWishlistSourceAutoSync,
    removeWishlistSource,
    retryWishlistItem,
    retryFailedWishlistItems,
    removeWishlistItem,
    triggerWishlistDownload,
    fetchSettings,
    updateSettings,
    openProgressStream,
    isPermissionError,
    playlistProviderLabel,
    type WishlistItem,
    type WishlistSource,
    type WishlistItemStatus,
    type ProgressSnapshot
  } from '#lib/api-client.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { wishlistFilterAnnouncement, wishlistLoadMoreAnnouncement } from '#lib/announcements.ts';
  import {
    isWishlistDownloadDisabled,
    retryFailedSummary,
    wishlistCountLabel,
    wishlistDownloadDisabledReason,
    type WishlistSettingsStatus
  } from '#lib/wishlist-copy.ts';
  import { formatCount, formatRelativeFuture, formatRelativeTime } from '#lib/formatters.ts';
  import {
    autoSyncFeedbackMessage,
    feedbackAnnouncementPoliteness,
    removeSourceFeedbackMessage,
    resolveSettingsFeedbackTarget,
    retryItemErrorToast,
    type WishlistFeedback
  } from './wishlist-feedback.ts';
  import { createWishlistItemsLoader, type WishlistPageSource } from './wishlist-items-loader.ts';

  type Filter = WishlistItemStatus | 'All';

  // Compact (below md): items carry a status word and a ⋯ menu, and a row with a song opens it;
  // md+ keeps the explicit In library / Retry / Remove controls on each row.
  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  const FILTERS: Filter[] = [
    'All',
    'Pending',
    'Downloading',
    'Downloaded',
    'SkippedOwned',
    'Failed',
    'NotFound'
  ];

  // The wire enum stays the filter value; people read these.
  const STATUS_LABEL: Record<Filter, string> = {
    All: 'All',
    Pending: 'Pending',
    Downloading: 'Downloading',
    Downloaded: 'Downloaded',
    SkippedOwned: 'Skipped',
    Failed: 'Failed',
    NotFound: 'Not found'
  };

  let sources = $state<WishlistSource[]>([]);
  let items = $state<WishlistItem[]>([]);
  let total = $state(0);
  let serverFailedCount = $state(0);
  // Album completion's queue, kept apart from the list you curated. Collapsed by default: it's
  // machinery you occasionally want to inspect, not something to scroll past every visit.
  // Download now, the Auto-download and Complete-albums switches and the album-fill list act on the
  // whole instance, so they are the admin's; a member requests and retries their own items.
  const admin = $derived(isAdmin(page.data.user));
  // The layout mounts the add-link dialog for requesters only, so the demo must not be offered it.
  const canRequest = $derived(canRequestMusic(page.data.user));

  let albumFillItems = $state<WishlistItem[]>([]);
  let albumFillTotal = $state(0);
  let albumFillOpen = $state(false);
  const albumFillId = $props.id();
  let loadingMoreUser = $state(false);
  let loadingMoreAlbumFill = $state(false);
  let loadMoreUserError = $state<string | null>(null);
  let loadMoreAlbumFillError = $state<string | null>(null);
  let userLoadMoreRef = $state<HTMLElement | null>(null);
  let albumFillLoadMoreRef = $state<HTMLElement | null>(null);
  let requestedHeadingRef = $state<HTMLHeadingElement | null>(null);
  let albumFillToggleRef = $state<HTMLElement | null>(null);
  let requestedListRef = $state<HTMLUListElement | null>(null);
  let albumFillListRef = $state<HTMLUListElement | null>(null);
  let emptyStateRef = $state<HTMLElement | null>(null);
  let pageEl = $state<HTMLElement | null>(null);
  let pageBannerEl = $state<HTMLElement | null>(null);
  let sheetBannerEl = $state<HTMLElement | null>(null);
  let sheetBodyEl = $state<HTMLElement | null>(null);
  let suppressRemoveAutoFocusItemId: number | null = null;

  function handleItemMenuCloseAutoFocus(itemId: number, e: Event) {
    if (suppressRemoveAutoFocusItemId !== itemId) return;
    e.preventDefault();
    suppressRemoveAutoFocusItemId = null;
  }

  function dismissPageBanner() {
    const handoff = captureBannerDismissHandoff({
      containers: pageBannerEl,
      fallbacks: [
        () => requestedHeadingRef,
        () => pageEl?.querySelector<HTMLElement>('h1[tabindex="-1"], button:not([disabled])')
      ]
    });
    banner = null;
    void handoff.complete();
  }

  function dismissSheetBanner() {
    const sheetContent = sheetBodyEl?.closest<HTMLElement>('[data-slot="bottom-sheet-content"]');
    const handoff = captureBannerDismissHandoff({
      containers: sheetBannerEl,
      fallbackToMain: false,
      fallbacks: [
        () =>
          sheetBodyEl?.querySelector<HTMLElement>(
            'button:not([disabled]), [role="switch"]:not([aria-disabled="true"]), a[href], input:not([disabled])'
          ),
        () => sheetContent?.querySelector<HTMLElement>('button:not([disabled])'),
        () => sheetContent
      ]
    });
    sheetBanner = null;
    void handoff.complete();
  }

  function isFocusedInside(el: HTMLElement | null): boolean {
    if (typeof document === 'undefined' || !el) return false;
    const active = document.activeElement;
    return active instanceof Node && (active === el || el.contains(active));
  }

  async function focusAfterFinalPageUnmount(
    source: WishlistPageSource,
    firstNewItemId: number | null
  ): Promise<void> {
    await tick();
    if (firstNewItemId != null) {
      const listEl = source === 'user' ? requestedListRef : albumFillListRef;
      const itemEl = listEl?.querySelector<HTMLElement>(
        `li[data-wishlist-item-id="${firstNewItemId}"]`
      );
      if (itemEl) {
        itemEl.focus();
        return;
      }
    }
    const fallback = source === 'user' ? requestedHeadingRef : albumFillToggleRef;
    fallback?.focus();
  }
  let statusFilter = $state<Filter>('All');
  let loading = $state(true);
  let error = $state<string | null>(null);
  // A 403 is a property of the account, not a transient failure: say so instead of offering a
  // Retry that can only fail the same way.
  let errorIsPermission = $state(false);
  let triggering = $state(false);
  let retryingFailed = $state(false);
  let banner = $state<WishlistFeedback | null>(null);
  let lastBanner: WishlistFeedback | null = null;
  $effect(() => {
    const current = banner;
    if (current && current !== lastBanner) {
      liveAnnouncer.announce(current.message, {
        politeness: feedbackAnnouncementPoliteness(current),
        channel: 'wishlist-banner'
      });
    }
    lastBanner = current;
  });
  let sheetBanner = $state<WishlistFeedback | null>(null);
  let lastSheetBanner: WishlistFeedback | null = null;
  $effect(() => {
    const current = sheetBanner;
    if (current && current !== lastSheetBanner) {
      liveAnnouncer.announce(current.message, {
        politeness: feedbackAnnouncementPoliteness(current),
        channel: 'wishlist-sheet-banner'
      });
    }
    lastSheetBanner = current;
  });

  function setSettingsFeedback(feedback: WishlistFeedback | null) {
    if (resolveSettingsFeedbackTarget(compact, settingsOpen) === 'sheet') {
      sheetBanner = feedback;
    } else {
      banner = feedback;
    }
  }
  let busyItems = $state(new Set<number>());
  let busySources = $state(new Set<number>());
  let progress = $state<ProgressSnapshot | null>(null);

  // Wishlist-download config: `downloadsEnabled` is the deploy-time feature switch; `autoDownload` is the
  // runtime toggle the owner flips below. Until settings load, null means "unknown" so nothing flashes.
  let downloadsEnabled = $state<boolean | null>(null);
  let autoDownload = $state<boolean | null>(null);
  let autoDownloadBusy = $state(false);
  let albumCompletion = $state<boolean | null>(null);
  let albumCompletionBusy = $state(false);
  let completionRunning = $state(false);

  // md+ stacks Downloads and Sources above the items, each from its own request. Until both have
  // answered the page shows a desktop skeleton, so a section landing late never pushes the list
  // down. Retries keep the settled flags true so retrying one section stays in place.
  let sourcesSettled = $state(false);
  let settingsSettled = $state(false);
  let sourcesStatus = $state<WishlistSettingsStatus>('loading');
  let sourcesError = $state<string | null>(null);
  let sourcesRetrying = $state(false);
  let settingsStatus = $state<WishlistSettingsStatus>('loading');
  let settingsError = $state<string | null>(null);
  let settingsRetrying = $state(false);

  async function loadSources() {
    if (sourcesStatus === 'error') {
      sourcesRetrying = true;
    } else if (!sourcesSettled) {
      sourcesStatus = 'loading';
    }
    try {
      const result = await fetchWishlistSources();
      sources = result.sources;
      sourcesError = null;
      sourcesStatus = 'ready';
    } catch (err) {
      sourcesError =
        err instanceof Error && err.message
          ? err.message
          : 'Check your connection and try again to manage synced playlists.';
      sourcesStatus = 'error';
    } finally {
      sourcesRetrying = false;
      sourcesSettled = true;
    }
  }

  async function loadSettings() {
    if (settingsStatus === 'error') {
      settingsRetrying = true;
    } else if (!settingsSettled) {
      settingsStatus = 'loading';
    }
    try {
      const settings = await fetchSettings();
      downloadsEnabled = settings.downloads.enabled;
      autoDownload = settings.downloads.autoDownload;
      albumCompletion = settings.downloads.albumCompletion ?? false;
      settingsError = null;
      settingsStatus = 'ready';
    } catch (err) {
      settingsError =
        err instanceof Error && err.message
          ? err.message
          : 'Auto-download and album completion controls are temporarily unavailable.';
      settingsStatus = 'error';
    } finally {
      settingsRetrying = false;
      settingsSettled = true;
    }
  }

  async function retryWishlistLoad(): Promise<void> {
    const retries: Promise<void>[] = [loadItems()];
    if (settingsStatus === 'error') retries.push(loadSettings());
    if (sourcesStatus === 'error') retries.push(loadSources());
    await Promise.all(retries);
  }

  // Every switch on this page is bound through a getter/setter: it shows the request's intent
  // while it runs and the saved value after, so a failed request puts the thumb back. (A one-way
  // `checked` leaves it flipped over a setting that did not change.)
  let autoDownloadPending = $state<boolean | null>(null);
  let albumCompletionPending = $state<boolean | null>(null);
  let autoSyncPending = $state<Record<number, boolean>>({});

  async function onToggleAlbumCompletion() {
    if (albumCompletion === null) return;
    const next = !albumCompletion;
    albumCompletionBusy = true;
    albumCompletionPending = next;
    setSettingsFeedback(null);
    try {
      await updateSettings({ downloads: { albumCompletion: next } });
      albumCompletion = next;

      if (!next) {
        setSettingsFeedback({
          type: 'success',
          message:
            'Album completion off — nothing new will be queued. Already-queued tracks still download.'
        });
        return;
      }

      // Run a pass immediately. The background loop ticks hourly, so without this, switching the
      // feature on appears to do nothing at all for up to an hour.
      await runCompletionPass('Album completion on.');
    } catch (err) {
      setSettingsFeedback({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to update album completion'
      });
    } finally {
      albumCompletionPending = null;
      albumCompletionBusy = false;
    }
  }

  /** Runs one pass and reports the outcome — including, explicitly, a zero. */
  async function runCompletionPass(prefix = '') {
    const result = await runAlbumCompletion();
    setSettingsFeedback({
      type: 'success',
      message: `${prefix} ${albumCompletionSummary(result)}`.trim()
    });
    if (result.tracksQueued > 0) {
      albumFillOpen = true;
      await loadItems(true);
    }
  }

  async function onRunCompletionNow() {
    completionRunning = true;
    setSettingsFeedback(null);
    try {
      await runCompletionPass();
    } catch (err) {
      setSettingsFeedback({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to run album completion'
      });
    } finally {
      completionRunning = false;
    }
  }

  async function onToggleAutoDownload() {
    if (autoDownload === null) return;
    const next = !autoDownload;
    autoDownloadBusy = true;
    autoDownloadPending = next;
    setSettingsFeedback(null);
    try {
      await updateSettings({ downloads: { autoDownload: next } });
      autoDownload = next;
      setSettingsFeedback({
        type: 'success',
        message: next
          ? 'Auto-download on — new liked tracks will download automatically.'
          : 'Auto-download off — use “Download now” to fetch pending tracks.'
      });
    } catch (err) {
      setSettingsFeedback({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to update auto-download'
      });
    } finally {
      autoDownloadPending = null;
      autoDownloadBusy = false;
    }
  }

  const wishlistLoader = createWishlistItemsLoader<Filter>({
    getFilter: () => statusFilter,
    isAdmin: () => admin,
    getItems: () => items,
    getTotal: () => total,
    getAlbumFillItems: () => albumFillItems,
    getAlbumFillTotal: () => albumFillTotal,
    fetchPage: fetchWishlist,
    hasRequestsInFlight,
    isPermissionError,
    onLoadingChange: (next) => {
      loading = next;
    },
    onErrorChange: (nextError, isPermission) => {
      error = nextError;
      errorIsPermission = isPermission;
    },
    onLoadingMoreChange: (source, next) => {
      if (source === 'user') loadingMoreUser = next;
      else loadingMoreAlbumFill = next;
    },
    onLoadMoreErrorChange: (source, nextError) => {
      if (source === 'user') loadMoreUserError = nextError;
      else loadMoreAlbumFillError = nextError;
    },
    onSuccess: (result, activeFilter, quiet, announceFilter) => {
      items = result.items;
      total = result.total;
      serverFailedCount = result.failedCount;
      albumFillItems = result.albumFillItems;
      albumFillTotal = result.albumFillTotal;
      unfilteredInFlight = result.hasOutstanding ?? false;
      if (announceFilter && !quiet) {
        const visibleCount =
          result.items.length === 0 && result.albumFillTotal === 0
            ? 0
            : result.total + result.albumFillTotal;
        liveAnnouncer.announce(
          wishlistFilterAnnouncement(
            STATUS_LABEL[activeFilter],
            activeFilter === 'All',
            visibleCount
          ),
          { politeness: 'polite', channel: 'wishlist-filter' }
        );
      }
    },
    onAppendPage: (source, nextItems, nextTotal, nextFailedCount) => {
      const previousItems = source === 'user' ? items : albumFillItems;
      const previousIds = new Set(previousItems.map((i) => i.id));
      const appendedVisible = nextItems.filter(
        (i) => !previousIds.has(i.id) && !pendingRemoval.has(i.id)
      );
      const nextVisibleCount = nextItems.filter((i) => !pendingRemoval.has(i.id)).length;
      const nextVisibleTotal = Math.max(0, nextTotal - (nextItems.length - nextVisibleCount));
      const loadMoreButton = source === 'user' ? userLoadMoreRef : albumFillLoadMoreRef;
      const shouldMoveFocus = nextItems.length >= nextTotal && isFocusedInside(loadMoreButton);

      if (source === 'user') {
        items = nextItems;
        total = nextTotal;
        if (nextFailedCount != null) serverFailedCount = nextFailedCount;
      } else {
        albumFillItems = nextItems;
        albumFillTotal = nextTotal;
      }

      liveAnnouncer.announce(
        wishlistLoadMoreAnnouncement(appendedVisible.length, nextVisibleCount, nextVisibleTotal),
        {
          politeness: 'polite',
          channel: source === 'user' ? 'wishlist-load-more-user' : 'wishlist-load-more-albumfill'
        }
      );

      if (shouldMoveFocus) {
        void focusAfterFinalPageUnmount(source, appendedVisible[0]?.id ?? null);
      }
    },
    onErrorAnnounce: (message, source) => {
      if (source != null || errorIsPermission) {
        liveAnnouncer.announce(message, {
          politeness: 'assertive',
          channel:
            source === 'user'
              ? 'wishlist-load-more-error-user'
              : source === 'albumfill'
                ? 'wishlist-load-more-error-albumfill'
                : 'wishlist-error'
        });
      }
    }
  });

  function loadItems(quiet = false, announceFilter = false) {
    return wishlistLoader.loadItems(quiet, announceFilter);
  }

  $effect(() => () => wishlistLoader.abort());

  $effect(() => {
    untrack(() => {
      void loadSources();
      void loadSettings();
    });
  });

  // Reload the item list whenever the status filter changes.
  let previousFilter: Filter | null = null;
  $effect(() => {
    const next = statusFilter;
    const changed = previousFilter !== null && previousFilter !== next;
    previousFilter = next;
    void loadItems(false, changed);
  });

  // Live download progress: refresh the list when a download run finishes.
  // Non-admins receive only idle SSE frames from /api/enrichment/progress, so skip the stream for them.
  $effect(() => {
    if (!admin) return;
    let wasRunning = false;
    const close = openProgressStream((snapshot) => {
      progress = snapshot;
      const running = snapshot.download?.status === 'Running';
      if (running) wasRunning = true;
      else if (wasRunning) {
        wasRunning = false;
        void loadItems();
        void loadSources();
      }
    });
    return () => close();
  });

  // Reload when a track or playlist is added from another surface (e.g. the top bar's Add from link).
  $effect(() =>
    onWishlistActivity(() => {
      void loadItems(true);
      void loadSources();
    })
  );

  // While a download run is active, poll the list so rows move Pending → Downloading → Downloaded
  // live instead of only refreshing once the run completes. Quiet reload = no spinner flicker.
  $effect(() => {
    if (!downloadingNow) return;
    return poll(() => loadItems(true), 3000);
  });

  // Nobody but an admin is told about a run, so their own waiting rows (regardless of active status
  // filter) keep the list fresh, and so does a source just added whose rows have not saved yet.
  let unfilteredInFlight = $state(false);
  const sourcesSyncing = $derived(!admin && hasSourcesSyncing(sources));
  const requestsInFlight = $derived(!admin && (unfilteredInFlight || sourcesSyncing));
  $effect(() =>
    watchRequestsInFlight(requestsInFlight, async () => {
      if (sourcesSyncing) await loadSources();
      await loadItems(true);
    })
  );

  async function onTriggerDownload() {
    triggering = true;
    banner = null;
    try {
      await triggerWishlistDownload();
      banner = { type: 'success', message: 'Download started.' };
    } catch (err) {
      banner = {
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to start download'
      };
    } finally {
      triggering = false;
    }
  }

  async function onRetryAllFailed() {
    retryingFailed = true;
    banner = null;
    try {
      banner = {
        type: 'success',
        message: retryFailedSummary(await retryFailedWishlistItems(), admin)
      };
      await loadItems();
    } catch (err) {
      banner = {
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to requeue items'
      };
    } finally {
      retryingFailed = false;
    }
  }

  function setBusyItem(id: number, busy: boolean) {
    const next = new Set(busyItems);
    if (busy) next.add(id);
    else next.delete(id);
    busyItems = next;
  }

  let pickerItem = $state<WishlistItem | null>(null);
  let pickerOpen = $state(false);

  function openSourcePicker(item: WishlistItem) {
    pickerItem = item;
    pickerOpen = true;
  }

  async function onRetry(item: WishlistItem) {
    setBusyItem(item.id, true);
    try {
      await retryWishlistItem(item.id);
      await loadItems();
    } catch (err) {
      const retryError = retryItemErrorToast(item.title, err);
      toast.error(retryError.message, { description: retryError.description });
    } finally {
      setBusyItem(item.id, false);
    }
  }

  // Removing an item is common and cheap, so it gets an Undo instead of a confirm. The API has no
  // way to put a deleted row back (DELETE is a hard delete and there is no add-item endpoint), so
  // the undo is faithful by never sending the DELETE until the window closes: the row hides now,
  // and the request goes out when the toast auto-closes or is dismissed. Undo just un-hides it.
  // A reload inside the window drops the removal, which fails safe — the item is still there.
  let pendingRemoval = $state(new Set<number>());

  function setPendingRemoval(id: number, pending: boolean) {
    const next = new Set(pendingRemoval);
    if (pending) next.add(id);
    else next.delete(id);
    pendingRemoval = next;
  }

  async function commitRemoveItem(item: WishlistItem) {
    if (!pendingRemoval.has(item.id)) return;
    try {
      await removeWishlistItem(item.id);
      if (items.some((i) => i.id === item.id)) {
        items = items.filter((i) => i.id !== item.id);
        total = Math.max(0, total - 1);
        if (item.status === 'Failed' || item.status === 'NotFound') {
          serverFailedCount = Math.max(0, serverFailedCount - 1);
        }
      }
      if (albumFillItems.some((i) => i.id === item.id)) {
        albumFillItems = albumFillItems.filter((i) => i.id !== item.id);
        albumFillTotal = Math.max(0, albumFillTotal - 1);
      }
    } catch (err) {
      // A toast, not the banner: this can land after you've left the page.
      toast.error(`Couldn't remove “${item.title}”`, {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      setPendingRemoval(item.id, false);
    }
  }

  function onRemoveItem(item: WishlistItem, options?: { fromMenu?: boolean }) {
    if (pendingRemoval.has(item.id)) return;
    const inUserList = visibleItems.some((i) => i.id === item.id);
    const list = inUserList ? visibleItems : visibleAlbumFill;
    const listRef = inUserList ? requestedListRef : albumFillListRef;
    const removedIndex = list.findIndex((i) => i.id === item.id);
    if (options?.fromMenu) {
      suppressRemoveAutoFocusItemId = item.id;
    }
    const handoff = captureListRemovalHandoff({
      containers: [listRef, activeMenuContainer()],
      keys: list.map((i) => i.id),
      removedIndex,
      resolveItem: (id) => {
        const row = listRef?.querySelector<HTMLElement>(`li[data-wishlist-item-id="${id}"]`);
        return (
          row?.querySelector<HTMLElement>(
            'button[aria-label^="Remove "], button[aria-label^="More for "]'
          ) ?? row
        );
      },
      fallbacks: inUserList
        ? [
            () => requestedHeadingRef,
            () => emptyStateRef?.querySelector<HTMLElement>('button:not([disabled]), a[href]'),
            () => emptyStateRef,
            () => albumFillToggleRef
          ]
        : [
            () => albumFillToggleRef,
            () => requestedHeadingRef,
            () => emptyStateRef?.querySelector<HTMLElement>('button:not([disabled]), a[href]'),
            () => emptyStateRef
          ]
    });
    setPendingRemoval(item.id, true);
    void handoff.complete();
    scheduleUndoableToast({
      message: 'Removed from wishlist',
      description: item.title,
      onUndo: () => {
        setPendingRemoval(item.id, false);
      },
      onCommit: () => {
        void commitRemoveItem(item);
      }
    });
  }

  const visibleItems = $derived(items.filter((i) => !pendingRemoval.has(i.id)));
  const visibleAlbumFill = $derived(albumFillItems.filter((i) => !pendingRemoval.has(i.id)));
  const visibleTotal = $derived(Math.max(0, total - (items.length - visibleItems.length)));
  const visibleAlbumFillTotal = $derived(
    Math.max(0, albumFillTotal - (albumFillItems.length - visibleAlbumFill.length))
  );

  function setBusySource(id: number, busy: boolean) {
    const next = new Set(busySources);
    if (busy) next.add(id);
    else next.delete(id);
    busySources = next;
  }

  async function onToggleAutoSync(source: WishlistSource, on: boolean) {
    setBusySource(source.id, true);
    autoSyncPending = { ...autoSyncPending, [source.id]: on };
    setSettingsFeedback(null);
    try {
      const result = await setWishlistSourceAutoSync(source.id, on);
      sources = sources.map((s) => (s.id === source.id ? { ...s, autoSync: result.autoSync } : s));
      setSettingsFeedback({
        type: 'success',
        message: autoSyncFeedbackMessage(source.name, result.autoSync)
      });
    } catch (err) {
      setSettingsFeedback({
        type: 'error',
        message: err instanceof Error ? err.message : 'Update failed'
      });
    } finally {
      const rest = { ...autoSyncPending };
      delete rest[source.id];
      autoSyncPending = rest;
      setBusySource(source.id, false);
    }
  }

  const SOURCES_NOTE =
    'The switch is auto-sync: on, a source keeps following new tracks; off, it was a one-time snapshot.';

  // Removing a source drops its subscription and sync history (items it already added stay). That
  // is not undone by adding it again, so it gets the same AlertDialog as removing a person.
  let sourceToRemove = $state<WishlistSource | null>(null);
  let removeSourceOpen = $state(false);

  function askRemoveSource(source: WishlistSource) {
    sourceToRemove = source;
    removeSourceOpen = true;
  }

  async function onRemoveSource(source: WishlistSource) {
    setBusySource(source.id, true);
    setSettingsFeedback(null);
    try {
      await removeWishlistSource(source.id);
      sources = sources.filter((s) => s.id !== source.id);
      setSettingsFeedback({
        type: 'success',
        message: removeSourceFeedbackMessage(source.name)
      });
    } catch (err) {
      setSettingsFeedback({
        type: 'error',
        message: err instanceof Error ? err.message : 'Remove failed'
      });
    } finally {
      setBusySource(source.id, false);
    }
  }

  // Three token-based treatments: neutral (queued/in-progress/skipped), destructive (failed), and
  // primary (downloaded) — no hardcoded brand/traffic-light hexes.
  function statusBadgeClass(status: WishlistItemStatus): string {
    switch (status) {
      case 'Downloaded':
        return 'border-0 bg-primary/12 text-primary';
      case 'Failed':
      case 'NotFound':
        return 'border-0 bg-destructive/10 text-destructive-text';
      default:
        return 'border-0 bg-muted text-muted-foreground';
    }
  }

  function statusWord(item: WishlistItem): string {
    return item.status === 'Downloaded' && item.downloadedSongId == null
      ? 'Adding…'
      : (STATUS_LABEL[item.status] ?? item.status);
  }

  // A small status dot to reinforce the badge without relying on color alone — neutral/destructive/primary.
  function statusDotClass(status: WishlistItemStatus): string {
    switch (status) {
      case 'Downloaded':
        return 'bg-primary';
      case 'Failed':
      case 'NotFound':
        return 'bg-destructive';
      default:
        return 'bg-muted-foreground-dim';
    }
  }

  function fmtDuration(ms: number): string {
    const total = Math.round(ms / 1000);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return `${m}:${s.toString().padStart(2, '0')}`;
  }

  const downloadingNow = $derived(progress?.download?.status === 'Running');
  const downloadDisabled = $derived(
    isWishlistDownloadDisabled({ downloadsEnabled, triggering, downloadingNow })
  );
  const downloadsDisabledTitle = $derived(
    wishlistDownloadDisabledReason({ downloadsEnabled, settingsStatus })
  );
  // Show the toggle/hint only when the feature is available on this deployment.
  const showAutoDownloadControl = $derived(
    admin && downloadsEnabled === true && autoDownload !== null
  );
  const showDownloadsError = $derived(admin && settingsStatus === 'error' && !errorIsPermission);
  const showSourcesError = $derived(sourcesStatus === 'error' && !errorIsPermission);
  const sectionsPending = $derived(!compact && !(sourcesSettled && settingsSettled));
  const autoDownloadOff = $derived(showAutoDownloadControl && autoDownload === false);
  const showCheckAlbums = $derived(albumCompletion === true && showAutoDownloadControl);

  // A phone opens on the list: Downloads and Sources (five rows and two footnotes) used to sit
  // above it and push "Requested" under the tab bar, so a status chip filtered a list nobody
  // could see. There they open in a sheet from the nav bar's More, and the one state that
  // explains the list (auto-download off: pending tracks wait) rides in the subtitle. md+ has the
  // room and keeps both sections inline.
  let settingsOpen = $state(false);
  const showSettingsRow = $derived(
    showAutoDownloadControl || showDownloadsError || sources.length > 0 || showSourcesError
  );
  $effect(() => {
    if (!compact) settingsOpen = false;
  });
  $effect(() => {
    if (!settingsOpen) sheetBanner = null;
  });
  const hasDownloadsNote = $derived(
    (autoDownloadOff && !downloadingNow && !errorIsPermission) || albumCompletion === true
  );

  // The subtitle is the list's status summary: how many items this view holds, how many failed
  // (failed and not found, as Retry failed treats them — counted server-side so lists larger than
  // one page still report the full count, adjusted for pending undoable removals), then what the
  // downloader is doing.
  const pendingFailedRemovals = $derived(
    items.filter(
      (i) => pendingRemoval.has(i.id) && (i.status === 'Failed' || i.status === 'NotFound')
    ).length
  );
  const failedCount = $derived(
    statusFilter === 'All' ? Math.max(0, serverFailedCount - pendingFailedRemovals) : 0
  );
  const meta = $derived.by(() => {
    // Nothing until the list has loaded: "0 queued" over a spinner is not a status.
    if (error) return undefined;
    if (loading) return null;
    const parts = [
      wishlistCountLabel(visibleTotal, statusFilter === 'All' ? null : STATUS_LABEL[statusFilter])
    ];
    if (failedCount > 0) parts.push(`${failedCount.toLocaleString()} failed`);
    if (downloadingNow) parts.push(`downloading ${progress?.downloaded ?? 0}`);
    else if (compact && autoDownloadOff && !errorIsPermission) parts.push('auto-download off');
    return parts.join(' · ');
  });
</script>

{#snippet feedbackBanner(feedback: WishlistFeedback, onDismiss: () => void)}
  <div
    class="text-subheadline flex items-start gap-2 rounded-xl py-1 pr-1 pl-4 md:text-sm {feedback.type ===
    'success'
      ? 'bg-primary/10 text-foreground'
      : 'bg-destructive/10 text-destructive-text'}"
  >
    {#if feedback.type === 'success'}
      <CircleCheck class="text-primary mt-2.5 size-4 shrink-0" aria-hidden="true" />
    {:else}
      <AlertCircle class="mt-2.5 size-4 shrink-0" aria-hidden="true" />
    {/if}
    <p class="flex-1 py-2">{feedback.message}</p>
    <Button
      variant="ghost"
      size="icon"
      class="size-11 shrink-0 rounded-full md:size-8"
      aria-label="Dismiss"
      onclick={onDismiss}
    >
      <X />
    </Button>
  </div>
{/snippet}

{#snippet loadMoreRow(
  source: WishlistPageSource,
  shown: number,
  rowTotal: number,
  busy: boolean,
  rowError: string | null
)}
  <GroupedList.Row
    bind:ref={
      () => (source === 'user' ? userLoadMoreRef : albumFillLoadMoreRef),
      (el) => {
        if (source === 'user') userLoadMoreRef = el;
        else albumFillLoadMoreRef = el;
      }
    }
    class="md:px-7"
    onclick={() => wishlistLoader.loadMore(source)}
    {busy}
    value="Showing {shown.toLocaleString()} of {rowTotal.toLocaleString()}"
  >
    <span
      class={cn(
        'text-body flex items-center gap-2 font-medium md:text-sm',
        busy ? 'text-muted-foreground' : 'text-primary'
      )}
    >
      {#if busy}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
        Loading…
      {:else}
        Load more
      {/if}
    </span>
    {#if rowError}
      <span class="text-footnote text-destructive-text mt-0.5 md:text-xs">
        {rowError} — Try again
      </span>
    {/if}
  </GroupedList.Row>
{/snippet}

{#snippet sectionHeader(title: string, count?: number, first = false)}
  <h2
    class={cn(
      'text-headline flex items-baseline gap-2 px-4 pb-1 md:px-7 md:pt-5 md:text-sm md:font-semibold',
      first ? 'pt-3' : 'pt-6'
    )}
  >
    {title}
    {#if count != null}
      <span class="text-subheadline text-muted-foreground font-normal tabular-nums md:text-xs">
        {count.toLocaleString()}
      </span>
    {/if}
  </h2>
{/snippet}

{#snippet downloadAction()}
  {#if compact}
    {#if admin}
      <!-- The page's one prominent action keeps its tint fill in the bar's capsule. -->
      <Button
        size="icon"
        onclick={onTriggerDownload}
        disabled={downloadDisabled}
        title={downloadsDisabledTitle}
        aria-label={downloadingNow ? `Downloading ${progress?.downloaded ?? 0}` : 'Download now'}
      >
        {#if triggering || downloadingNow}<Loader2 class="animate-spin" />{:else}<Download />{/if}
      </Button>
    {/if}
  {:else}
    <Button
      variant="outline"
      size="sm"
      class="h-8 gap-1.5 px-2.5"
      onclick={onRetryAllFailed}
      disabled={retryingFailed || downloadingNow}
      title="Put every failed or not-found item back in the queue so the next download retries it"
    >
      {#if retryingFailed}<Loader2 class="size-4 animate-spin" />{:else}<RotateCw
          class="size-4"
        />{/if}
      <span class="text-nav-sm">Retry failed</span>
    </Button>
    {#if admin}
      <Button
        size="sm"
        class="h-8 gap-1.5 px-2.5"
        onclick={onTriggerDownload}
        disabled={downloadDisabled}
        title={downloadsDisabledTitle}
      >
        {#if triggering || downloadingNow}<Loader2 class="size-4 animate-spin" />{:else}<Download
            class="size-4"
          />{/if}
        <!-- Sized for a three-digit "Downloading 000…" from the start: the run's status arrives
             after the page, and the label growing then pushed Retry failed and the title aside. -->
        <span class="text-nav-sm inline-grid text-center tabular-nums">
          <span class="invisible col-start-1 row-start-1" aria-hidden="true">Downloading 000…</span>
          <span class="col-start-1 row-start-1">
            {downloadingNow ? `Downloading ${progress?.downloaded ?? 0}…` : 'Download now'}
          </span>
        </span>
      </Button>
    {/if}
  {/if}
{/snippet}

{#snippet moreItems(DropdownMenu: DropdownMenuModule)}
  {#if compact}
    <DropdownMenu.Item disabled={retryingFailed || downloadingNow} onSelect={onRetryAllFailed}>
      <RotateCw /> Retry failed
    </DropdownMenu.Item>
  {/if}
  {#if showCheckAlbums}
    <DropdownMenu.Item disabled={completionRunning} onSelect={onRunCompletionNow}>
      <Disc3 /> Check albums now
    </DropdownMenu.Item>
  {/if}
  {#if compact && showSettingsRow}
    <DropdownMenu.Separator />
    <DropdownMenu.Item onSelect={() => (settingsOpen = true)}>
      <SlidersHorizontal /> Download settings…
    </DropdownMenu.Item>
  {/if}
{/snippet}

<div bind:this={pageEl} class="flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <PageToolbarV2
      title="Wishlist"
      {meta}
      metaFrom="lg"
      actions={downloadAction}
      more={compact || showCheckAlbums ? moreItems : undefined}
    >
      {#snippet filterRow()}
        {#each FILTERS as f (f)}
          <FilterChip pressed={statusFilter === f} onclick={() => (statusFilter = f)}>
            {STATUS_LABEL[f]}
          </FilterChip>
        {/each}
      {/snippet}
    </PageToolbarV2>

    {#if admin && downloadsEnabled === false && !errorIsPermission}
      <div class="px-4 pt-2 md:px-7">
        <div
          role="status"
          class="bg-muted text-muted-foreground text-subheadline flex items-start gap-2.5 rounded-xl px-4 py-3 md:text-sm"
        >
          <TriangleAlert class="text-warning-text mt-0.5 size-4 shrink-0" aria-hidden="true" />
          <p class="min-w-0 flex-1">
            Wishlist downloads are turned off in server configuration. Enable wishlist downloads on
            the server to download queued tracks.
          </p>
        </div>
      </div>
    {/if}

    {#if banner}
      <div bind:this={pageBannerEl} class="px-4 pt-2 md:px-7">
        {@render feedbackBanner(banner, dismissPageBanner)}
      </div>
    {/if}

    {#if !compact && !sectionsPending}
      <!-- Downloads: the two deployment switches as list rows (a switch belongs in a row), each
           saying what it does — a hover title never reaches a phone. -->
      {#if showAutoDownloadControl || showDownloadsError}
        {@render sectionHeader('Downloads')}
        <div role="group" aria-label="Downloads" class="md:max-w-3xl">
          {#if showDownloadsError}
            <LoadErrorState
              variant="row"
              grouped={false}
              class="md:px-7"
              title="Couldn't load download settings"
              detail={settingsError}
              onRetry={loadSettings}
              retrying={settingsRetrying}
              announceChannel="wishlist-settings-error"
            />
          {:else}
            {@render downloadsRows('md:px-7')}
          {/if}
        </div>
        {#if showAutoDownloadControl}
          <div class="text-footnote text-muted-foreground space-y-1 px-4 pt-1.5 md:px-7 md:text-xs">
            {@render downloadsNote()}
          </div>
        {/if}
      {/if}

      <!-- Sources -->
      {#if sources.length > 0 || showSourcesError}
        {@render sectionHeader('Sources', sources.length > 0 ? sources.length : undefined)}
        <div role="group" aria-label="Sources" class="md:max-w-3xl">
          {#if showSourcesError}
            <LoadErrorState
              variant="row"
              grouped={false}
              class="md:px-7"
              title="Couldn't load playlist sources"
              detail={sourcesError}
              onRetry={loadSources}
              retrying={sourcesRetrying}
              announceChannel="wishlist-sources-error"
            />
          {:else}
            {@render sourcesRows('md:px-7')}
          {/if}
        </div>
        {#if sources.length > 0 && !showSourcesError}
          <p class="text-footnote text-muted-foreground px-4 pt-1.5 md:px-7 md:text-xs">
            {SOURCES_NOTE}
          </p>
        {/if}
      {/if}
    {/if}

    <!-- Items -->
    {#if error && errorIsPermission}
      <div class="flex flex-col items-center justify-center px-6 py-12 text-center">
        <Lock class="text-muted-foreground mb-3 size-9" aria-hidden="true" />
        <p class="text-body text-foreground font-medium md:text-sm">{error}</p>
        <p class="text-subheadline text-muted-foreground mt-1 max-w-sm md:text-sm">
          This account can't manage the wishlist, so trying again won't change anything.
        </p>
      </div>
    {:else if error}
      <LoadErrorState
        variant="empty"
        title="Couldn't load wishlist"
        detail={error}
        onRetry={retryWishlistLoad}
        retrying={loading}
        announceChannel="wishlist-error"
      />
    {:else if sectionsPending}
      <SkeletonRegion label="Loading the wishlist…" announceChannel="wishlist-loading" class="pb-8">
        <div class="px-4 pt-5 md:max-w-3xl md:px-7">
          <Skeleton class="mb-2 h-4 w-24" />
          <div class="space-y-3 py-2">
            {#each Array(2) as _, i (i)}
              <div class="flex items-center justify-between gap-4 py-1.5">
                <div class="min-w-0 flex-1 space-y-1.5">
                  <Skeleton class="h-4 w-36" />
                  <Skeleton class="h-3 w-64 max-w-full" />
                </div>
                <Skeleton class="h-6 w-11 shrink-0 rounded-full" />
              </div>
            {/each}
          </div>
        </div>
        <div class="px-4 pt-6 md:px-7">
          <Skeleton class="mb-2 h-4 w-24" />
          <div class="space-y-1">
            {#each Array(5) as _, i (i)}
              <div class="flex min-h-14 items-center gap-3 py-2">
                <Skeleton class="size-10 shrink-0 rounded-sm" />
                <div class="min-w-0 flex-1 space-y-1.5">
                  <Skeleton class="h-4 w-48 max-w-full" />
                  <Skeleton class="h-3 w-64 max-w-full" />
                </div>
                <Skeleton class="h-3.5 w-10 shrink-0" />
                <Skeleton class="h-5 w-20 shrink-0 rounded-full" />
              </div>
            {/each}
          </div>
        </div>
      </SkeletonRegion>
    {:else if loading}
      <div role="status" class="flex items-center justify-center py-12">
        <Loader2 class="text-muted-foreground size-6 animate-spin" aria-hidden="true" />
        <span class="sr-only">Loading the wishlist…</span>
      </div>
    {:else if visibleItems.length === 0 && visibleAlbumFillTotal === 0}
      <div
        bind:this={emptyStateRef}
        tabindex="-1"
        class="focus-visible:ring-ring focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset"
      >
        {#if statusFilter !== 'All'}
          <EmptyState
            icon={Heart}
            title="No {STATUS_LABEL[statusFilter].toLowerCase()} wishlist items"
            hint="Try another filter or show all wishlist items."
            action={{ label: 'Show all', onclick: () => (statusFilter = 'All') }}
          />
        {:else}
          <EmptyState
            icon={Heart}
            title="No wishlist items yet"
            hint={canRequest
              ? 'Paste a Spotify or YouTube link to request a track or subscribe to a playlist.'
              : 'Requested tracks and followed playlists show up here.'}
            action={canRequest
              ? {
                  label: 'Add from link',
                  icon: Link2,
                  variant: 'default',
                  onclick: () => addLinkDialog.open()
                }
              : undefined}
          />
        {/if}
      </div>
    {:else}
      {#if visibleItems.length > 0}
        <!-- No count: the subtitle already says how many. On a phone it is the first thing
             under the chips, so it sits close under them. -->
        <h2
          bind:this={requestedHeadingRef}
          tabindex="-1"
          class={cn(
            'text-headline focus-visible:ring-ring flex items-baseline gap-2 px-4 pb-1 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:px-7 md:pt-5 md:text-sm md:font-semibold',
            compact ? 'pt-3' : 'pt-6'
          )}
        >
          Requested
        </h2>
        <ul bind:this={requestedListRef} aria-label="Requested tracks">
          {#each visibleItems as item (item.id)}
            {@render itemRow(item)}
          {/each}
        </ul>
        {#if items.length < total}
          {@render loadMoreRow(
            'user',
            visibleItems.length,
            visibleTotal,
            loadingMoreUser,
            loadMoreUserError
          )}
        {/if}
      {/if}

      <!-- Deliberately outside the "you have items" branch: turning album completion on for the
           first time leaves you with zero requested items and a full fill queue, which is exactly
           when hiding it would read as "it did nothing". -->
      {#if visibleAlbumFillTotal > 0}
        <!-- Album completion's own queue. Separate and collapsed: it's a background drip that can
             dwarf the list you curated, and it pages separately for the same reason. -->
        <div class="mt-4">
          <GroupedList.Row
            bind:ref={albumFillToggleRef}
            class="md:px-7"
            onclick={() => (albumFillOpen = !albumFillOpen)}
            disclosure={{ open: albumFillOpen, controls: albumFillId }}
            label="Album fill"
            value={visibleAlbumFillTotal.toLocaleString()}
            sublabel="Tracks queued to complete albums you already own part of"
          >
            {#snippet leading()}
              <ChevronRight
                class="text-muted-foreground size-5 shrink-0 transition-transform duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] {albumFillOpen
                  ? 'rotate-90'
                  : ''}"
                aria-hidden="true"
              />
            {/snippet}
          </GroupedList.Row>
          {#if albumFillOpen}
            <ul id={albumFillId} bind:this={albumFillListRef} aria-label="Album fill">
              {#each visibleAlbumFill as item (item.id)}
                {@render itemRow(item)}
              {/each}
            </ul>
            {#if albumFillItems.length < albumFillTotal}
              {@render loadMoreRow(
                'albumfill',
                visibleAlbumFill.length,
                visibleAlbumFillTotal,
                loadingMoreAlbumFill,
                loadMoreAlbumFillError
              )}
            {/if}
          {/if}
        </div>
      {/if}
    {/if}
  </ScrollArea>
</div>

<!-- A phone's Downloads and Sources: the same rows as md+'s inline sections, in a sheet. It comes
     before the Remove source alert on purpose: portals keep this order in the body, and the alert
     must land above the sheet it is opened from. -->
{#if compact}
  <BottomSheet.Root bind:open={settingsOpen} title="Download settings">
    {#snippet trailing()}
      <BottomSheet.Action prominent onclick={() => (settingsOpen = false)}>Done</BottomSheet.Action>
    {/snippet}
    <div bind:this={sheetBodyEl} class="flex flex-col gap-7 pb-2">
      {#if sheetBanner}
        <div bind:this={sheetBannerEl} class="px-4">
          {@render feedbackBanner(sheetBanner, dismissSheetBanner)}
        </div>
      {/if}
      {#if showAutoDownloadControl || showDownloadsError}
        <GroupedList.Section
          header="Downloads"
          footer={showAutoDownloadControl && hasDownloadsNote ? downloadsFooter : undefined}
        >
          {#if showDownloadsError}
            <LoadErrorState
              variant="row"
              grouped={false}
              title="Couldn't load download settings"
              detail={settingsError}
              onRetry={loadSettings}
              retrying={settingsRetrying}
              announceChannel="wishlist-settings-error"
            />
          {:else}
            {@render downloadsRows('')}
            {#if showCheckAlbums}
              <!-- The More menu's "Check albums now", beside the switch it belongs to. -->
              <GroupedList.Row disabled={completionRunning} onclick={onRunCompletionNow}>
                <span class="text-body text-primary flex items-center gap-2">
                  {#if completionRunning}<Loader2
                      class="size-4 animate-spin"
                      aria-hidden="true"
                    />{:else}<Disc3 class="size-4" aria-hidden="true" />{/if}
                  Check albums now
                </span>
              </GroupedList.Row>
            {/if}
          {/if}
        </GroupedList.Section>
      {/if}
      {#if sources.length > 0 || showSourcesError}
        <GroupedList.Section header="Sources" footer={showSourcesError ? undefined : SOURCES_NOTE}>
          {#if showSourcesError}
            <LoadErrorState
              variant="row"
              grouped={false}
              title="Couldn't load playlist sources"
              detail={sourcesError}
              onRetry={loadSources}
              retrying={sourcesRetrying}
              announceChannel="wishlist-sources-error"
            />
          {:else}
            {@render sourcesRows('')}
          {/if}
        </GroupedList.Section>
      {/if}
    </div>
  </BottomSheet.Root>
{/if}

<AlertDialog.Root bind:open={removeSourceOpen}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Remove “{sourceToRemove?.name ?? 'this source'}”?</AlertDialog.Title>
      <AlertDialog.Description>
        Its tracks stop syncing into your wishlist and its sync history is dropped — adding it again
        starts over. Tracks it already added stay on the wishlist and in your library.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        variant="destructive"
        onclick={() => {
          removeSourceOpen = false;
          if (sourceToRemove) void onRemoveSource(sourceToRemove);
        }}
      >
        Remove source
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<WishlistSourcePickerSheet
  bind:open={pickerOpen}
  item={pickerItem}
  {admin}
  onPicked={() => void loadItems()}
/>

{#snippet downloadsRows(rowClass: string)}
  <GroupedList.Row
    class={rowClass}
    label="Auto-download"
    sublabel="Newly liked tracks download in the background"
  >
    {#snippet trailing()}
      <Switch
        bind:checked={
          () => autoDownloadPending ?? autoDownload ?? false, () => void onToggleAutoDownload()
        }
        disabled={autoDownloadBusy}
        aria-label="Auto-download new tracks"
      />
    {/snippet}
  </GroupedList.Row>
  <GroupedList.Row
    class={rowClass}
    label="Complete albums"
    sublabel="Owning one track of an album queues the rest"
  >
    {#snippet trailing()}
      <Switch
        bind:checked={
          () => albumCompletionPending ?? albumCompletion ?? false,
          () => void onToggleAlbumCompletion()
        }
        disabled={albumCompletionBusy}
        aria-label="Complete albums automatically"
      />
    {/snippet}
  </GroupedList.Row>
{/snippet}

{#snippet downloadsNote()}
  {#if autoDownloadOff && !downloadingNow && !errorIsPermission}
    <p>
      Auto-download is off — pending tracks stay queued and won’t download on their own. Use
      Download now for a one-off sweep.
    </p>
  {/if}
  {#if albumCompletion}
    <!-- "Checking now…" is an expression so it keeps its leading space: Svelte trims the
         whitespace a block starts with. -->
    <p>
      Album completion runs every hour, a few albums at a time and always behind anything you asked
      for.{completionRunning ? ' Checking now…' : ''}
    </p>
  {/if}
{/snippet}

{#snippet downloadsFooter()}
  <div class="space-y-1">{@render downloadsNote()}</div>
{/snippet}

{#snippet sourcesRows(rowClass: string)}
  {#each sources as source (source.id)}
    {@const busy = busySources.has(source.id)}
    <GroupedList.Row
      class={rowClass}
      label={source.name}
      sublabel="{playlistProviderLabel(source.provider)}{source.sourceType === 'LikedSongs'
        ? ''
        : ' playlist'} · {formatCount(source.itemCount, 'track')}"
    >
      {#if source.lastSyncedAtUtc}
        <span class="text-footnote text-muted-foreground md:text-xs">
          Synced {formatRelativeTime(source.lastSyncedAtUtc)}
        </span>
      {/if}
      {#snippet leading()}
        {#if source.imageUrl}
          <img
            src={source.imageUrl}
            alt=""
            class="size-10 shrink-0 rounded-sm object-cover"
            crossorigin="anonymous"
          />
        {:else}
          <span
            class="bg-muted text-muted-foreground flex size-10 items-center justify-center rounded-sm"
            aria-hidden="true"
          >
            {#if source.sourceType === 'LikedSongs'}<Heart
                class="size-5"
              />{:else if source.provider === 'youtube'}<ListVideo class="size-5" />{:else}<Music
                class="size-5"
              />{/if}
          </span>
        {/if}
      {/snippet}
      {#snippet trailing()}
        <span class="flex items-center gap-1">
          <Switch
            bind:checked={
              () => autoSyncPending[source.id] ?? source.autoSync,
              (on) => void onToggleAutoSync(source, on)
            }
            disabled={busy}
            aria-label="Auto-sync {source.name}"
          />
          <Button
            variant="ghost"
            size="icon"
            class="text-muted-foreground size-11 shrink-0 rounded-full md:size-8"
            aria-label="Remove {source.name}"
            title="Remove source"
            disabled={busy}
            onclick={() => askRemoveSource(source)}
          >
            <Trash2 />
          </Button>
        </span>
      {/snippet}
    </GroupedList.Row>
  {/each}
{/snippet}

{#snippet statusInline(item: WishlistItem)}
  {@const failed = item.status === 'Failed' || item.status === 'NotFound'}
  <span
    class="flex shrink-0 items-center gap-1 {failed
      ? 'text-destructive-text'
      : item.status === 'Downloaded'
        ? 'text-foreground'
        : 'text-muted-foreground'}"
  >
    {#if item.status === 'Downloaded' && item.downloadedSongId != null}
      <CircleCheck class="text-primary size-4" aria-hidden="true" />
    {:else if item.status === 'Downloading' || (item.status === 'Downloaded' && item.downloadedSongId == null)}
      <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
    {:else}
      <span class="size-2 shrink-0 rounded-full {statusDotClass(item.status)}" aria-hidden="true"
      ></span>
    {/if}
    {statusWord(item)}<span aria-hidden="true">&nbsp;·</span>
  </span>
{/snippet}

{#snippet itemRow(item: WishlistItem)}
  {@const failed = item.status === 'Failed' || item.status === 'NotFound'}
  {@const songId = item.downloadedSongId}
  {@const busy = busyItems.has(item.id)}
  <li
    data-wishlist-item-id={item.id}
    tabindex="-1"
    class="group/item md:hover:bg-accent focus-visible:ring-ring relative flex items-center gap-3 pl-4 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:px-7"
  >
    <div
      class="bg-muted mt-2.5 size-11 shrink-0 self-start overflow-hidden rounded-sm md:mt-0 md:size-10 md:self-center"
    >
      {#if item.albumArt}
        <img
          src={item.albumArt}
          alt=""
          loading="lazy"
          class="size-full object-cover"
          crossorigin="anonymous"
        />
      {:else}
        <div class="flex size-full items-center justify-center">
          <Music class="text-muted-foreground size-4" aria-hidden="true" />
        </div>
      {/if}
    </div>
    <!-- The hairline hangs off the text column (an inset separator). -->
    <div
      class="after:bg-separator relative flex min-h-16 min-w-0 flex-1 items-center gap-3 self-stretch py-2.5 pr-4 after:absolute after:inset-x-0 after:bottom-0 after:h-(--hairline) group-last/item:after:hidden md:min-h-14 md:pr-0 md:after:hidden"
    >
      <div class="min-w-0 flex-1">
        {#if compact && songId != null}
          <!-- On a phone the row itself opens the song (the desktop's In library button): the
               title is a button stretched over the row; the disclosure and menu sit above it. -->
          <button
            type="button"
            class="text-body active:after:bg-accent block w-full truncate text-left after:absolute after:inset-0 focus-visible:underline focus-visible:outline-hidden"
            onclick={() => songDetail.open(songId)}
          >
            {item.title}
          </button>
        {:else}
          <div class="text-body truncate md:text-sm md:font-medium">{item.title}</div>
        {/if}
        <div
          class="text-subheadline text-muted-foreground flex min-w-0 items-center gap-1.5 md:block md:truncate md:text-xs"
        >
          {#if compact}
            <!-- A phone's status: glyph + word at the head of the second line (the title keeps the
                 row's width; the ⋯ menu is the only trailing item). -->
            {@render statusInline(item)}
          {/if}
          <span class="min-w-0 truncate">
            {item.artist}{item.album ? ` · ${item.album}` : ''}{item.downloadProvider &&
            (item.status === 'Downloaded' || songId != null)
              ? ` · via ${item.downloadProvider}`
              : ''}{item.fallbackFromProvider && item.status === 'Downloaded'
              ? ` · ${item.fallbackFromProvider} was unavailable${item.libraryBuildStatus === 'Done' ? ', upgrade pending' : ''}`
              : ''}
          </span>
        </div>
        {#if (item.lastError || (admin && item.providerAttempts?.length)) && failed}
          {#if admin}
            {#if item.lastError}
              {@const why = describeDownloadError(item.lastError)}
              <p class="text-footnote mt-0.5 md:text-xs">
                <span class="text-destructive-text">{why.summary}</span>
                {#if why.next}<span class="text-muted-foreground"> {why.next}</span>{/if}
              </p>
            {/if}
            {#if item.providerAttempts && item.providerAttempts.length > 0}
              <div class="text-footnote text-muted-foreground mt-0.5 space-y-0.5 md:text-xs">
                {#each item.providerAttempts as attempt, idx (`${attempt.provider}-${idx}`)}
                  <div class="truncate">
                    <span class="text-foreground font-medium">{attempt.provider}:</span>
                    {' '}{attempt.status === 'NotFound'
                      ? attempt.error || 'Not found'
                      : attempt.error
                        ? `${attempt.status} (${attempt.error})`
                        : attempt.status}
                  </div>
                {/each}
              </div>
            {/if}
            {#if item.lastError}
              <!-- The raw worker output, readable on a phone (a title tooltip never shows there). -->
              <details class="text-footnote relative z-10 md:text-xs">
                <!-- 44pt tall on touch (it was 34): the raw error is one tap away, so that tap must land. -->
                <summary
                  class="text-muted-foreground hover:text-foreground w-fit cursor-pointer py-1 select-none pointer-coarse:flex pointer-coarse:min-h-11 pointer-coarse:min-w-11 pointer-coarse:items-center pointer-coarse:py-0"
                >
                  Details
                </summary>
                <pre
                  class="bg-muted text-muted-foreground text-nav-xs mt-0.5 mb-1 max-h-40 overflow-auto rounded-md p-2 font-mono leading-snug break-all whitespace-pre-wrap">{item.lastError}</pre>
              </details>
            {/if}
          {:else if item.lastError}
            <p class="text-footnote text-destructive-text mt-0.5 md:text-xs">{item.lastError}</p>
          {/if}
        {/if}
        {#if item.status === 'Failed'}
          <div class="text-footnote text-muted-foreground mt-0.5 truncate md:text-xs">
            {#if item.nextAttemptAtUtc}
              Retries automatically {formatRelativeFuture(
                item.nextAttemptAtUtc
              )}{item.attemptCount > 0
                ? ` · ${item.attemptCount} attempt${item.attemptCount === 1 ? '' : 's'} so far`
                : ''}
            {:else}
              No more automatic retries{item.attemptCount > 0
                ? ` after ${item.attemptCount} attempt${item.attemptCount === 1 ? '' : 's'}`
                : ''} — press Retry to try again
            {/if}
          </div>
        {/if}
      </div>

      {#if compact}
        <!-- The row's menu: Open in library · Retry · Remove. Top-aligned, beside the title and
             artist lines, so a failed row's error and Details below don't push it downwards. -->
        <LazyDropdownMenu>
          {#snippet trigger({ props })}
            <Button
              {...props}
              variant="ghost"
              size="icon"
              class="text-muted-foreground relative z-10 -ml-1 size-11 shrink-0 self-start rounded-full"
              aria-label="More for {item.title}"
              disabled={busy}
            >
              {#if busy}<Loader2 class="animate-spin" />{:else}<Ellipsis />{/if}
            </Button>
          {/snippet}
          {#snippet content(DropdownMenu)}
            <DropdownMenu.Content
              align="end"
              class="min-w-52"
              onCloseAutoFocus={(e) => handleItemMenuCloseAutoFocus(item.id, e)}
            >
              {#if songId != null}
                <DropdownMenu.Item onSelect={() => songDetail.open(songId)}>
                  <CircleCheck />
                  {item.libraryBuildStatus === 'Done'
                    ? 'Open in library'
                    : item.libraryEnrichmentStatus === 'NeedsReview'
                      ? 'Open (needs review)'
                      : 'Open (processing)'}
                </DropdownMenu.Item>
              {/if}
              {#if failed}
                <DropdownMenu.Item onSelect={() => openSourcePicker(item)}>
                  <Search /> Pick source
                </DropdownMenu.Item>
                <DropdownMenu.Item onSelect={() => onRetry(item)}>
                  <RotateCw /> Retry
                </DropdownMenu.Item>
              {/if}
              {#if songId != null || failed}<DropdownMenu.Separator />{/if}
              <DropdownMenu.Item
                variant="destructive"
                onSelect={() => onRemoveItem(item, { fromMenu: true })}
              >
                <Trash2 /> Remove
              </DropdownMenu.Item>
            </DropdownMenu.Content>
          {/snippet}
        </LazyDropdownMenu>
      {:else}
        {#if songId != null}
          <Button
            variant={item.libraryBuildStatus === 'Done' ? 'tinted' : 'outline'}
            size="sm"
            class="h-8 shrink-0 gap-1 px-2.5 text-xs font-medium"
            title="Open this song in your library"
            onclick={() => songDetail.open(songId)}
          >
            {#if item.libraryBuildStatus === 'Done'}
              <CircleCheck class="size-3.5 shrink-0" />
              In library
            {:else if item.libraryEnrichmentStatus === 'NeedsReview'}
              Needs review
            {:else}
              Processing
            {/if}
          </Button>
        {/if}

        <span class="text-muted-foreground w-12 shrink-0 text-right text-xs tabular-nums">
          {fmtDuration(item.durationMs)}
        </span>

        <Badge
          class="{statusBadgeClass(item.status)} gap-1.5"
          title={item.status === 'Downloaded' && songId == null
            ? 'Downloaded — being added to your library'
            : undefined}
        >
          <span class="size-1.5 shrink-0 rounded-full {statusDotClass(item.status)}"></span>
          {statusWord(item)}
        </Badge>

        {#if failed}
          <Button
            variant="outline"
            size="sm"
            class="h-8 shrink-0 gap-1 px-2.5 text-xs font-medium"
            disabled={busy}
            onclick={() => openSourcePicker(item)}
          >
            <Search class="size-3.5 shrink-0" aria-hidden="true" />
            Pick source
          </Button>
          <Button
            variant="ghost"
            size="icon"
            class="shrink-0"
            aria-label="Retry {item.title}"
            title="Retry"
            disabled={busy}
            onclick={() => onRetry(item)}
          >
            <RotateCw class="size-4" />
          </Button>
        {/if}
        <Button
          variant="ghost"
          size="icon"
          class="shrink-0"
          aria-label="Remove {item.title}"
          title="Remove"
          disabled={busy}
          onclick={() => onRemoveItem(item)}
        >
          <Trash2 class="size-4" />
        </Button>
      {/if}
    </div>
  </li>
{/snippet}

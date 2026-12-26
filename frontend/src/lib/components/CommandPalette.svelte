<script module lang="ts">
  import type { AlbumSummary, ApiSong, PaletteArtistSummary } from '#lib/api-client.ts';
  import {
    albumSearchFields,
    createPaletteSearchCaches,
    getPaletteArtistSummaries,
    indexPaletteArtists,
    playlistSearchFields,
    trackSearchFields,
    warmPaletteSearchCache as warmPaletteSearchCacheWithCaches
  } from '#lib/components/command-palette-search.ts';

  // Per-row search entry caches for playlists, tracks, and albums (object-identity WeakMaps), plus
  // a string-keyed normalized-label cache for artists so unchanged artist names survive `builtSongs`
  // refreshes without repeating Unicode normalization.
  const paletteSearchCaches = createPaletteSearchCaches();
  const trackSearchCache = paletteSearchCaches.tracks;
  const albumSearchCache = paletteSearchCaches.albums;
  const artistSearchCache = paletteSearchCaches.artists;
  const playlistSearchCache = paletteSearchCaches.playlists;

  function warmPaletteSearchCache(
    songs: Parameters<typeof warmPaletteSearchCacheWithCaches>[0],
    albumList: Parameters<typeof warmPaletteSearchCacheWithCaches>[1],
    playlistList: Parameters<typeof warmPaletteSearchCacheWithCaches>[2]
  ): () => void {
    return warmPaletteSearchCacheWithCaches(songs, albumList, playlistList, paletteSearchCaches);
  }
</script>

<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import {
    AudioLines,
    Bug,
    CircleUser,
    Cpu,
    FlaskConical,
    Globe,
    Link,
    Loader2,
    Settings,
    SlidersHorizontal,
    Sparkles,
    TrendingUp,
    TriangleAlert,
    type LucideIcon
  } from '@lucide/svelte';
  import * as Command from '#lib/components/ui/command/index.ts';
  import { trackEvent } from '#lib/analytics/umami.ts';
  import {
    commandPaletteLabel,
    commandPaletteStatus
  } from '#lib/components/command-palette-status.ts';
  import CatalogPaletteResults from '#lib/components/CatalogPaletteResults.svelte';
  import CatalogPreviewBar from '#lib/components/CatalogPreviewBar.svelte';
  import { catalogPreview, previewAvailable } from '#lib/catalog-preview.svelte.ts';
  import { localPlayback, playerStore } from '#lib/stores/player.svelte.ts';
  import * as Dialog from '#lib/components/ui/dialog/index.ts';
  import { navGroupsFor, tabsFor } from '#lib/nav.ts';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { isApplePlatform } from '#lib/keyboard.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { sectionHref, visibleSections } from '#lib/components/settings/sections.ts';
  import { commandPalette } from '#lib/stores/command-palette.svelte.ts';
  import { parseMusicLink } from '#lib/music-link.ts';
  import { holdAppInert } from '#lib/actions/inert-app.ts';
  import { playlistSubtitle } from '#lib/playlists.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { indexForSearch, rankBySearch, searchTerms } from '#lib/search/match.ts';
  import { cn } from '#lib/utils.ts';
  import { glassOverlay } from '#lib/glass/glass-overlay.svelte.ts';
  import { toast } from 'svelte-sonner';
  import { hardwareMode, isSecretPhrase } from '#lib/hardware/hardware-mode.svelte.ts';
  import {
    applyLoopingCommand,
    hasLoopingKey,
    parseLoopingCommand,
    type LoopingCommand
  } from '#lib/looping.svelte.ts';

  // Cap each result group so typing stays snappy on large libraries.
  const MAX_PER_GROUP = 8;
  const SEARCH_SETTLE_MS = 1_000;

  type NavCommand = {
    label: string;
    href: string;
    icon: LucideIcon;
    keywords: string;
    group: string;
  };

  // Every nav destination, flattened from the shared role-filtered groups so the "Pages" results
  // read exactly like the sidebar and can never miss (or over-offer) a route — the hand-kept
  // list this replaced had no entry for Overview, Liked songs, Wishlist, Playlist sync, Stats
  // or History. The group name joins the haystack, so typing "manage" surfaces everything
  // under Manage; a member only gets Listen destinations.
  const NAV_COMMANDS = $derived.by<NavCommand[]>(() => {
    const groups = navGroupsFor(page.data.user);
    const commands: NavCommand[] = groups.flatMap((group) =>
      group.items.map((item) => ({
        label: item.label,
        href: item.href,
        icon: item.icon,
        keywords: `${group.label} ${item.keywords ?? ''}`.toLowerCase(),
        group: group.label
      }))
    );
    // Admin diagnostic tools live under Settings -> Diagnostics rather than the primary sidebar,
    // so index them explicitly for admins here so Cmd/Ctrl+K still jumps straight to them.
    if (isAdmin(page.data.user)) {
      commands.push(
        {
          label: 'Diagnostics',
          href: '/settings?tab=diagnostics',
          icon: FlaskConical,
          keywords: 'settings diagnostics benchmarks developer tools',
          group: 'Settings'
        },
        {
          label: 'Grader trial',
          href: '/grader-trial',
          icon: FlaskConical,
          keywords: 'settings diagnostics jev decision model ai grader benchmark compare label',
          group: 'Diagnostics'
        },
        {
          label: 'Performance',
          href: '/performance',
          icon: TrendingUp,
          keywords: 'settings diagnostics timeline regression version trends over time',
          group: 'Diagnostics'
        }
      );
    }
    // Settings and the account for everyone. A member's nav has no Settings item (it lives under
    // Manage), yet their passkeys and sign-out are there — and on a phone the only
    // other way in is the avatar, so the palette must find them too.
    if (!commands.some((c) => c.href === '/settings')) {
      commands.push({
        label: 'Settings',
        href: '/settings',
        icon: Settings,
        keywords: 'settings preferences config',
        group: 'Account'
      });
    }
    if (visibleSections(page.data.user).some((section) => section.id === 'preferences')) {
      commands.push({
        label: 'Preferences',
        href: sectionHref('preferences'),
        icon: SlidersHorizontal,
        keywords:
          'preferences settings scrobbling last.fm lastfm listenbrainz keyboard shortcuts push notifications',
        group: 'Settings'
      });
    }
    if (visibleSections(page.data.user).some((section) => section.id === 'whats-new')) {
      commands.push({
        label: 'What’s new',
        href: sectionHref('whats-new'),
        icon: Sparkles,
        keywords: "what's new whats release notes changelog version features fixes performance",
        group: 'Settings'
      });
    }
    commands.push({
      label: 'Account',
      href: '/settings?tab=account',
      icon: CircleUser,
      keywords: 'account profile passkeys sign out log out switch accounts pair phone device',
      group: 'Account'
    });
    return commands;
  });

  // bits-ui's Dialog binds cleanly to a plain local $state; the shared store
  // (driven by the global shortcut + header badge) is mirrored into it.
  let dialogOpen = $state(false);
  $effect(() => {
    dialogOpen = commandPalette.open;
    // However it closes, a reopen must not search the catalog again.
    if (!commandPalette.open) catalogQuery = null;
  });

  // The page behind the palette leaves the accessibility tree while it is open (inert-app.ts).
  $effect(() => (dialogOpen ? holdAppInert() : undefined));

  function handleOpenChange(value: boolean) {
    dialogOpen = value;
    commandPalette.setOpen(value);
  }

  let query = $state('');

  // ── the catalog ─────────────────────────────────────────────────────────────
  // Beyond the library: the admin can search the music catalog for what they typed (⌘↵, or the
  // last row), hear a result and queue its download without leaving the palette. Only on request,
  // because every catalog search is a call to an outside service.
  const canSearchCatalog = $derived(canRequestMusic(page.data.user));
  const MIN_CATALOG_QUERY = 2;
  // Never for the easter egg or a `looping:<key>` query: the key must not leave the device.
  const offersCatalog = $derived.by(
    () => canSearchCatalog && query.trim().length >= MIN_CATALOG_QUERY && !secret && !loopingCommand
  );
  /** The query the catalog was searched for; its results show only while the field still says it. */
  let catalogQuery = $state<string | null>(null);
  const catalogShown = $derived(catalogQuery !== null && catalogQuery === query.trim());
  let catalogStatus = $state('');
  let highlighted = $state('');
  let catalogResults = $state<ReturnType<typeof CatalogPaletteResults> | null>(null);
  let listEl = $state<HTMLElement | null>(null);
  const canPreview = previewAvailable();

  const modifierHint = $derived(isApplePlatform() ? '⌘↵' : 'Ctrl ↵');

  // Asked for once, for exactly that text: editing the field forgets it, so typing back to the same
  // words does not search the catalog again unasked.
  $effect(() => {
    const typed = query.trim();
    untrack(() => {
      if (catalogQuery !== null && catalogQuery !== typed) catalogQuery = null;
    });
  });

  $effect(() => {
    if (!catalogShown) catalogStatus = '';
  });

  function searchCatalog() {
    if (!offersCatalog) return;
    rememberSearch();
    catalogQuery = query.trim();
    // The results open at the top of the list, and the row that asked for them may have been at
    // the bottom of a long one.
    void tick().then(() => listEl?.scrollTo({ top: 0 }));
  }

  // ⌘↵ / Ctrl+↵ is the catalog key: on a catalog row it adds that track, anywhere else it searches
  // the catalog for the query. Caught on the way down, before the list's own Enter handling.
  function onKeydownCapture(event: KeyboardEvent) {
    if (event.key !== 'Enter' || !(event.metaKey || event.ctrlKey) || !canSearchCatalog) return;
    event.preventDefault();
    event.stopPropagation();
    if (catalogShown && catalogResults?.addByValue(highlighted)) return;
    searchCatalog();
  }

  // A preview never outlives the palette, and gives way to the library player.
  $effect(() => {
    if (!dialogOpen) untrack(() => catalogPreview.release());
  });
  $effect(() => () => catalogPreview.release());
  $effect(() => {
    if (localPlayback.isPlaying) untrack(() => catalogPreview.yieldToMainPlayer());
  });

  // The palette reads the shared songs store rather than fetching its own copy:
  // one full-library download per session, already warm on any page that has
  // shown the library, and the exact rows the detail panel resolves against —
  // so picking a track can open it with no further request.
  const songCount = $derived(songsStore.songs.length);
  const songsLoading = $derived(songsStore.isLoading && songCount === 0);
  const playlistsLoading = $derived(playlistsStore.isLoading && !playlistsStore.hasLoaded);
  const loading = $derived(songsLoading || playlistsLoading);
  const songsFailed = $derived(
    Boolean(songsStore.error) && songCount === 0 && !songsStore.isLoading
  );
  const playlistsFailed = $derived(
    Boolean(playlistsStore.error) && !playlistsStore.hasLoaded && !playlistsStore.isLoading
  );
  const libraryLoadError = $derived.by(() => {
    if (songsFailed && playlistsFailed) return 'Couldn’t load your library or playlists.';
    if (songsFailed) return 'Couldn’t load your library.';
    if (playlistsFailed) return 'Couldn’t load your playlists.';
    return null;
  });

  function retryLibraryLoad() {
    if (songsFailed) void songsStore.loadSongs();
    if (playlistsFailed) void playlistsStore.load();
  }

  // Warm the stores and pre-fold playlist/track/album/artist entries in idle slices when the
  // palette opens. untrack: ensureLoaded and revalidate read the same loading flags the fetches
  // write, and a tracked read here would re-fire this effect on its own write.
  $effect(() => {
    if (!commandPalette.open) return;
    untrack(() => {
      songsStore.ensureLoaded();
      playlistsStore.revalidate();
    });
    const currentSongs = builtSongs;
    const currentAlbums = albums;
    const currentPlaylists = playlists;
    if (currentSongs.length === 0 && currentAlbums.length === 0 && currentPlaylists.length === 0) {
      return;
    }
    return warmPaletteSearchCache(currentSongs, currentAlbums, currentPlaylists);
  });

  // Only built songs can be opened/browsed from here, so scope every index to
  // them once instead of filtering per keystroke. Everything below is `$derived`
  // and therefore lazy — none of it runs while the dialog is closed or before the user types.
  const builtSongs = $derived(songsStore.builtSongs);
  const playlists = $derived(playlistsStore.playlists);

  // The same cards the Library page shows — one result per album even when it is split across
  // destination folders on disk, and the same `?album=` keys, because it is literally the same list.
  const albums = $derived<AlbumSummary[]>(songsStore.albums);
  const artists = $derived<PaletteArtistSummary[]>(
    getPaletteArtistSummaries(builtSongs, paletteSearchCaches)
  );

  // Per-entity folded haystacks, rebuilt only when the dataset changes and cached per row identity
  // (or normalized artist label) so unchanged rows skip Unicode normalization. Fields are passed
  // most-significant first, which ranks a title hit over an album hit (`#lib/search/match.ts`).
  const playlistIndex = $derived(
    indexForSearch(playlists, playlistSearchFields, playlistSearchCache)
  );
  const trackIndex = $derived(indexForSearch(builtSongs, trackSearchFields, trackSearchCache));
  const albumIndex = $derived(indexForSearch(albums, albumSearchFields, albumSearchCache));
  const artistIndex = $derived(indexPaletteArtists(artists, artistSearchCache));
  const navIndex = $derived(indexForSearch(NAV_COMMANDS, (c) => [c.label, c.keywords]));
  const actionIndex = indexForSearch(
    [
      {
        id: 'add-from-link',
        label: 'Add from link',
        keywords: 'add from link paste url import track video playlist spotify deezer youtube'
      }
    ],
    (a) => [a.label, a.keywords]
  );
  const showPlayerActionIndex = indexForSearch(
    [
      {
        id: 'show-player',
        label: 'Show player',
        keywords: 'show player restore mini player now playing audio music playback'
      }
    ],
    (a) => [a.label, a.keywords]
  );

  // A query is its terms: every term has to be found, in any field and in any order, over text
  // folded to letters and digits. That is what makes "best friend with fall out" find
  // "Best Friend (with Fall Out Boy)" — the old contiguous-substring match was stopped by the
  // bracket — and what lets "juice best friend" match a title plus its artist.
  const terms = $derived(searchTerms(query));
  const hasQuery = $derived(terms.length > 0);
  const canRestorePlayer = $derived(
    Boolean(playerStore.currentSong && playerStore.isMiniPlayerDismissed)
  );
  const matchesShowPlayer = $derived(
    canRestorePlayer && (!hasQuery || rankBySearch(showPlayerActionIndex, terms, 1).length > 0)
  );
  const detectedLink = $derived(canSearchCatalog ? parseMusicLink(query) : null);
  const matchesAddLink = $derived(
    canSearchCatalog && !detectedLink && hasQuery && rankBySearch(actionIndex, terms, 1).length > 0
  );
  // The easter egg (#lib/hardware): a whole-query secret phrase reveals the hardware skin's switch.
  // Phones have no arrow keys for the Konami code, and search is where they type.
  const secret = $derived(isSecretPhrase(query));

  // Looping, the problem reporter (#lib/looping.svelte.ts): `looping:<key>` turns it on for this
  // device, `looping:off` off. This is how the app shell and the installed web app get a key — they
  // have no address bar for `?looping=<key>`. Only where the instance names an inbox. The query is
  // never remembered as a recent search (it holds the key): this dismisses, it doesn't navigate.
  const loopingCommand = $derived(parseLoopingCommand(query));

  function runLoopingCommand(command: LoopingCommand) {
    dismiss();
    if (!applyLoopingCommand(command)) {
      toast.error('Couldn’t change the problem reporter', {
        description: 'This browser isn’t letting the app store anything.'
      });
    }
  }

  function toggleHardware() {
    const on = hardwareMode.unlocked ? hardwareMode.toggle() : hardwareMode.unlock();
    dismiss();
    toast(on ? 'Hardware mode' : 'Hardware mode off', {
      description: on
        ? 'SPEC-01 by Shu Ding. Switch it off under Appearance in the account menu.'
        : 'Search for spec-01 to switch it back on.'
    });
  }

  // Each group is ranked before it is capped, so the eight results shown are the eight *best*
  // ones. Guarded by `hasQuery` so opening the palette never evaluates the search indexes or
  // synchronous artist summaries before the user types.
  const navMatches = $derived(hasQuery ? rankBySearch(navIndex, terms, MAX_PER_GROUP * 2) : []);

  const libraryPlaylists = $derived(
    hasQuery ? rankBySearch(playlistIndex, terms, MAX_PER_GROUP) : []
  );
  const libraryArtists = $derived(hasQuery ? rankBySearch(artistIndex, terms, MAX_PER_GROUP) : []);
  const libraryAlbums = $derived(hasQuery ? rankBySearch(albumIndex, terms, MAX_PER_GROUP) : []);
  const libraryTracks = $derived(hasQuery ? rankBySearch(trackIndex, terms, MAX_PER_GROUP) : []);

  const hasLibraryResults = $derived(
    libraryPlaylists.length > 0 ||
      libraryArtists.length > 0 ||
      libraryAlbums.length > 0 ||
      libraryTracks.length > 0
  );

  const statusMessage = $derived(
    commandPaletteStatus({
      open: dialogOpen,
      query,
      hasQuery,
      catalogShown,
      catalogStatus,
      loading,
      libraryError: libraryLoadError,
      hasResults:
        matchesShowPlayer ||
        Boolean(detectedLink) ||
        matchesAddLink ||
        secret ||
        Boolean(loopingCommand) ||
        hasLibraryResults ||
        navMatches.length > 0,
      offersCatalog
    })
  );

  // Albums and tracks carry a second line. A phone stacks it under the title (the iOS search
  // result), so neither truncates the other; a desktop keeps one row with it right-aligned, capped
  // at half the row so a long album name cannot squeeze the title it describes to a few letters.
  const twoLine = 'flex min-w-0 flex-1 flex-col md:flex-row md:items-center md:gap-3';
  const secondLine =
    'text-muted-foreground text-footnote truncate md:ml-auto md:min-w-0 md:max-w-1/2 md:shrink-0 md:text-right md:text-xs';

  function trackArtist(s: ApiSong): string {
    return s.artist ?? s.albumArtist ?? 'Unknown Artist';
  }

  // ── before anything is typed ────────────────────────────────────────────────
  // Suggestions, not the whole map: recent searches, recently played tracks and a short "Go to"
  // (the tab roots and Settings). Listing every destination here only repeated the tab bar and the
  // hubs; typing still finds any page ("Pages" below).
  // Per account: the next one signed in here must not see what this one searched for.
  const RECENT_KEY = `mh:palette-recent:${untrack(() => page.data.user?.id) ?? ''}`;
  const MAX_RECENT = 5;
  function readRecent(): string[] {
    try {
      const raw = typeof localStorage === 'undefined' ? null : localStorage.getItem(RECENT_KEY);
      const parsed: unknown = raw ? JSON.parse(raw) : [];
      return Array.isArray(parsed)
        ? parsed.filter((q) => typeof q === 'string').slice(0, MAX_RECENT)
        : [];
    } catch {
      return [];
    }
  }
  // Per viewer and per browser — a convenience, so a blocked storage just starts empty.
  let recentSearches = $state<string[]>(readRecent());
  // A search counts once the typing pauses. How many results it had, never what was typed.
  $effect(() => {
    if (!dialogOpen || !query.trim() || secret || loopingCommand || loading) return;
    const results =
      navMatches.length +
      libraryPlaylists.length +
      libraryArtists.length +
      libraryAlbums.length +
      libraryTracks.length;
    const timer = setTimeout(
      () => trackEvent(results > 0 ? 'search-run' : 'search-no-results', { results }),
      SEARCH_SETTLE_MS
    );
    return () => clearTimeout(timer);
  });

  function rememberSearch() {
    const term = query.trim();
    if (!term) return;
    recentSearches = [
      term,
      ...recentSearches.filter((q) => q.toLowerCase() !== term.toLowerCase())
    ].slice(0, MAX_RECENT);
    try {
      localStorage.setItem(RECENT_KEY, JSON.stringify(recentSearches));
    } catch {
      /* not remembered */
    }
  }

  const recentlyPlayed = $derived.by(() => {
    if (hasQuery) return [];
    // Through the store, not off the row: a play counted since the rows were fetched is not there.
    // Single-pass top-MAX_RECENT scan over ISO-8601 UTC strings (lexicographic `>` matches
    // chronological order without allocating or sorting every played song).
    const top: { song: ApiSong; at: string }[] = [];
    for (const song of builtSongs) {
      const at = songsStore.playStatsOf(song).lastPlayedAtUtc;
      if (!at) continue;
      if (top.length === MAX_RECENT && !(at > top[MAX_RECENT - 1].at)) continue;
      let pos = top.length;
      while (pos > 0 && at > top[pos - 1].at) pos--;
      if (top.length < MAX_RECENT) top.push({ song, at });
      for (let j = top.length - 1; j > pos; j--) top[j] = top[j - 1];
      top[pos] = { song, at };
    }
    return top.map((played) => played.song);
  });

  const goTo = $derived.by<{ label: string; href: string; icon: LucideIcon }[]>(() => {
    const user = page.data.user;
    return [
      ...tabsFor(user).map((tab) => ({ label: tab.label, href: tab.root, icon: tab.icon })),
      { label: 'Settings', href: '/settings', icon: Settings }
    ];
  });

  function dismiss() {
    commandPalette.setOpen(false);
    query = '';
    catalogQuery = null;
  }

  function openAddFromLink(initialUrl?: string) {
    dismiss();
    addLinkDialog.open(initialUrl ? { initialUrl } : undefined);
  }

  function restorePlayer() {
    dismiss();
    playerStore.restoreMiniPlayer();
  }

  function navigate(href: string) {
    rememberSearch();
    dismiss();
    void goto(href);
  }

  // Tracks open the global song-detail overlay in place. It's mounted in the app
  // shell alongside this palette, and it resolves against the same rows we just
  // searched, so it paints immediately — no route change, no album drilldown, and
  // none of the requests either of those fan out.
  function openTrack(song: ApiSong) {
    rememberSearch();
    dismiss();
    songDetail.open(song.id);
  }
</script>

<!--
  Spotlight-shaped: a centred panel near the top on a desktop; on a phone a full-height page
  anchored under the status bar, the field at the top with Cancel beside it and the results filling
  the space down to the keyboard. That is a deliberate departure from iOS 26, whose search field
  sits above the keyboard: WebKit has no `interactive-widget`, so a bottom-docked field would need
  visual-viewport arithmetic to dodge the keyboard. No open animation on either (a keyboard-first,
  very frequent action).
-->
<!-- z-[75] (content and overlay): above Now Playing (60) and its nested sheets (70), below alerts
     (80). At the dialog default of z-50, ⌘K over Now Playing opened the palette invisibly UNDER it
     while its field still took the focus — typing and Space went into a hidden input. -->
<Dialog.Root bind:open={dialogOpen} onOpenChange={handleOpenChange}>
  <Dialog.Content
    showCloseButton={false}
    overlayClass="z-[75] data-open:animate-none! data-closed:animate-none!"
    class={cn(
      'z-[75] flex flex-col gap-0 overflow-hidden p-0 data-closed:animate-none! data-open:animate-none!',
      // Desktop: the panel, high enough that the whole list fits under it.
      'md:top-[10vh] md:max-w-2xl md:translate-y-0',
      // Phone: the whole screen, a plain page rather than a floating card.
      'max-md:bg-background max-md:inset-0 max-md:h-dvh max-md:max-h-none max-md:w-full max-md:max-w-none max-md:translate-x-0 max-md:translate-y-0 max-md:rounded-none max-md:pt-[env(safe-area-inset-top)] max-md:shadow-none max-md:ring-0'
    )}
    bodyClass="flex flex-1 flex-col gap-0 p-0"
  >
    <Dialog.Title class="sr-only">Search everywhere</Dialog.Title>
    <Dialog.Description class="sr-only">
      Search playlists, tracks, albums, artists and pages{canSearchCatalog
        ? ', or the music catalog'
        : ''}.
    </Dialog.Description>
    <Command.Root
      label={commandPaletteLabel(canSearchCatalog)}
      shouldFilter={false}
      bind:value={highlighted}
      onkeydowncapture={onKeydownCapture}
      class={cn(
        'max-md:bg-background h-auto min-h-0 flex-1 max-md:rounded-none! max-md:p-0 md:max-h-[80vh]',
        // Under the Glass theme the pane's glass is the palette's surface.
        glassOverlay.on && 'bg-transparent max-md:bg-transparent'
      )}
    >
      <div class="flex items-center gap-2 max-md:px-3 max-md:pt-2 max-md:pb-1">
        <div class="min-w-0 flex-1">
          <!-- "Search", as iOS words it: the scope ("tracks, albums, artists, pages") was cut off
               on a phone, and the description above already tells a screen reader. -->
          <Command.Input bind:value={query} placeholder="Search" />
        </div>
        <button
          type="button"
          onclick={dismiss}
          class="text-primary text-body focus-visible:ring-ring -mr-1 h-11 shrink-0 rounded-md px-2 focus-visible:ring-2 focus-visible:outline-hidden md:hidden"
        >
          Cancel
        </button>
      </div>
      <!-- md: top-[10vh] + this cap keeps the whole panel inside the viewport; the shadcn default
           (top-1/3 with a 60vh list) ran off the bottom of the page. On a phone the list takes the
           rest of the screen, with 44pt rows and body-size text.
           The checked-state indicator every command item renders is dead weight here — nothing
           in the palette is checkable — and its `ml-auto` fought the trailing meta column's own
           auto margin, leaving each row's group label at a different x. -->
      <Command.List
        bind:ref={listEl}
        aria-label="Search results"
        class="max-md:[&_[data-slot=command-item]]:text-body max-md:[&_[data-command-group-heading]]:text-footnote max-md:max-h-none max-md:min-h-0 max-md:flex-1 max-md:overscroll-contain max-md:px-2 max-md:pb-[max(16px,env(safe-area-inset-bottom))] md:max-h-[65vh] [&_.cn-command-item-indicator]:hidden max-md:[&_[data-slot=command-item]]:min-h-11 max-md:[&_[data-slot=command-item]]:gap-3"
      >
        <!-- The page commands are local, so they stay usable while the library
             dataset is still in flight — only the library groups wait. -->
        {#if matchesShowPlayer && playerStore.currentSong}
          <Command.Group heading="Player">
            <Command.Item value="action-show-player" onSelect={restorePlayer}>
              <AudioLines class="text-muted-foreground" />
              <span class={twoLine}>
                <span class="truncate">Show player</span>
                <span class={secondLine}>
                  {playerStore.currentSong.title} · {playerStore.currentSong.artist}
                </span>
              </span>
            </Command.Item>
          </Command.Group>
        {/if}

        {#if secret}
          <Command.Group heading="Easter egg">
            <Command.Item value="easter-egg-hardware" onSelect={toggleHardware}>
              <Cpu class="text-muted-foreground" />
              <span class="min-w-0 flex-1 truncate">
                {hardwareMode.enabled ? 'Switch hardware mode off' : 'Hardware mode'}
              </span>
            </Command.Item>
          </Command.Group>
        {/if}

        {#if loopingCommand}
          <Command.Group heading="Problem reporter">
            <Command.Item
              value="looping-command"
              onSelect={() => runLoopingCommand(loopingCommand)}
            >
              <Bug class="text-muted-foreground" />
              <span class="min-w-0 flex-1 truncate">
                {loopingCommand.kind === 'off'
                  ? hasLoopingKey()
                    ? 'Turn the problem reporter off on this device'
                    : 'The problem reporter is already off here'
                  : 'Turn the problem reporter on for this device'}
              </span>
            </Command.Item>
          </Command.Group>
        {/if}

        {#if detectedLink}
          <Command.Group heading="Add from link">
            <Command.Item value="add-from-link-url" onSelect={() => openAddFromLink(detectedLink)}>
              <Link class="text-muted-foreground" />
              <span class={twoLine}>
                <span class="truncate">Add from link</span>
                <span class={secondLine}>{detectedLink}</span>
              </span>
            </Command.Item>
          </Command.Group>
        {/if}

        <!-- Asked for, so first: the library groups below stay where they were. -->
        {#if catalogShown && catalogQuery}
          <CatalogPaletteResults
            bind:this={catalogResults}
            query={catalogQuery}
            onhighlight={(value) => (highlighted = value)}
            onnavigate={navigate}
            onstatus={(message) => (catalogStatus = message)}
            onclear={() => {
              query = '';
              catalogQuery = null;
            }}
          />
        {/if}

        {#if hasQuery && !matchesShowPlayer && !secret && !loopingCommand && !detectedLink && !matchesAddLink && !hasLibraryResults && navMatches.length === 0 && !loading && !libraryLoadError && !offersCatalog}
          <Command.Empty class="max-md:text-body text-muted-foreground">
            No results for “{query}”.
          </Command.Empty>
        {/if}

        {#if matchesAddLink}
          <Command.Group heading="Actions">
            <Command.Item value="action-add-from-link" onSelect={() => openAddFromLink()}>
              <Link class="text-muted-foreground" />
              <span class="min-w-0 flex-1 truncate">Add from link…</span>
            </Command.Item>
          </Command.Group>
        {/if}

        {#if !hasQuery}
          {#if recentSearches.length > 0}
            <Command.Group heading="Recent searches">
              {#each recentSearches as term (term)}
                <Command.Item
                  data-ui="CommandPalette: Recent search"
                  value={`recent-${term}`}
                  onSelect={() => (query = term)}
                >
                  <span class="min-w-0 flex-1 truncate">{term}</span>
                </Command.Item>
              {/each}
            </Command.Group>
          {/if}
          {#if recentlyPlayed.length > 0}
            <Command.Group heading="Recently played">
              {#each recentlyPlayed as track (track.id)}
                <Command.Item
                  data-ui="CommandPalette: Recently played"
                  value={`played-${track.id}`}
                  onSelect={() => openTrack(track)}
                >
                  <span class={twoLine}>
                    <span class="truncate">{track.title ?? track.fileName}</span>
                    <span class={secondLine}>{trackArtist(track)}</span>
                  </span>
                </Command.Item>
              {/each}
            </Command.Group>
          {/if}
          <Command.Group heading="Go to">
            {#each goTo as dest (dest.href)}
              <Command.Item
                data-ui="CommandPalette: Go to"
                value={`goto-${dest.href}`}
                onSelect={() => navigate(dest.href)}
              >
                <dest.icon class="text-muted-foreground" />
                <span class="min-w-0 flex-1 truncate">{dest.label}</span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if hasQuery && navMatches.length > 0}
          <Command.Group heading="Pages">
            {#each navMatches as cmd (`${cmd.group}:${cmd.label}`)}
              <Command.Item
                data-ui="CommandPalette: Page result"
                value={`nav-${cmd.group}-${cmd.label}`}
                onSelect={() => navigate(cmd.href)}
              >
                <cmd.icon class="text-muted-foreground" />
                <span class="min-w-0 flex-1 truncate">{cmd.label}</span>
                <!-- The group disambiguates the two "Artists" and the two "Albums" — one of each
                     is a library view, the other an Inbox review queue. -->
                <span class="text-muted-foreground text-footnote shrink-0 pl-3 md:text-xs">
                  {cmd.group}
                </span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if libraryPlaylists.length > 0}
          <Command.Group heading="Playlists">
            {#each libraryPlaylists as playlist (playlist.id)}
              <Command.Item
                data-ui="CommandPalette: Playlist result"
                value={`lib-playlist-${playlist.id}`}
                onSelect={() => navigate(`/playlists/${playlist.id}`)}
              >
                <span class={twoLine}>
                  <span class="truncate">{playlist.name}</span>
                  <span class={secondLine}>{playlistSubtitle(playlist)}</span>
                </span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if libraryArtists.length > 0}
          <Command.Group heading="Artists">
            {#each libraryArtists as artist (artist.key)}
              <Command.Item
                data-ui="CommandPalette: Artist result"
                value={`lib-artist-${artist.key}`}
                onSelect={() => navigate(`/library?artist=${encodeURIComponent(artist.key)}`)}
              >
                <span class="min-w-0 flex-1 truncate">{artist.label}</span>
                <span class="text-muted-foreground text-footnote shrink-0 pl-3 md:text-xs">
                  {artist.trackCount}
                  {artist.trackCount === 1 ? 'track' : 'tracks'}
                </span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if libraryAlbums.length > 0}
          <Command.Group heading="Albums">
            {#each libraryAlbums as album (album.key)}
              <Command.Item
                data-ui="CommandPalette: Album result"
                value={`lib-album-${album.key}`}
                onSelect={() => navigate(`/library?album=${encodeURIComponent(album.key)}`)}
              >
                <span class={twoLine}>
                  <span class="truncate">{album.title}</span>
                  <span class={secondLine}>{album.artist}</span>
                </span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if libraryTracks.length > 0}
          <Command.Group heading="Tracks">
            {#each libraryTracks as track (track.id)}
              <Command.Item
                data-ui="CommandPalette: Track result"
                value={`lib-track-${track.id}`}
                onSelect={() => openTrack(track)}
              >
                <span class={twoLine}>
                  <span class="truncate">{track.title ?? track.fileName}</span>
                  <span class={secondLine}>
                    {trackArtist(track)}{track.album ? ` · ${track.album}` : ''}
                  </span>
                </span>
              </Command.Item>
            {/each}
          </Command.Group>
        {/if}

        {#if loading && hasQuery}
          <div
            class="text-muted-foreground max-md:text-body flex items-center gap-2 px-3 py-6 text-sm"
          >
            <Loader2 class="size-4 animate-spin" />
            Loading library…
          </div>
        {/if}

        {#if libraryLoadError && hasQuery}
          <Command.Group heading="Library">
            <Command.Item value="library-retry" onSelect={retryLibraryLoad}>
              <TriangleAlert class="text-warning-text" />
              <span class="min-w-0 flex-1 truncate">{libraryLoadError}</span>
              <span class="text-muted-foreground text-footnote shrink-0 pl-3 md:text-xs">
                Try again
              </span>
            </Command.Item>
          </Command.Group>
        {/if}

        {#if offersCatalog && !catalogShown}
          <Command.Group heading="Catalog">
            <Command.Item value="catalog-search" onSelect={searchCatalog}>
              <Globe class="text-muted-foreground" />
              <span class="min-w-0 flex-1 truncate">Search the catalog for “{query.trim()}”</span>
              <kbd
                class="text-muted-foreground text-footnote hidden shrink-0 pl-3 font-sans md:inline md:text-xs"
              >
                {modifierHint}
              </kbd>
            </Command.Item>
          </Command.Group>
        {/if}
      </Command.List>
    </Command.Root>
    <div class="sr-only" role="status" aria-live="polite" aria-atomic="true">
      {statusMessage}
    </div>
    <!-- Outside the command root: it takes Enter for its highlighted row, so a button in here
         could not be pressed by key. -->
    {#if catalogPreview.track}
      <CatalogPreviewBar
        class="border-border shrink-0 border-t px-3 pt-2 pb-3 max-md:pb-[max(12px,env(safe-area-inset-bottom))]"
      />
    {/if}
    {#if catalogShown}
      <p class="text-muted-foreground hidden shrink-0 border-t px-3 py-2 text-xs md:block">
        {canPreview
          ? `↵ to open, or preview a song · ${modifierHint} to add a song`
          : `↵ to open, or add a song`}
      </p>
    {/if}
  </Dialog.Content>
</Dialog.Root>

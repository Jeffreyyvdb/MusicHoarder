<script module lang="ts">
  import type { AlbumDetailResult, AlbumLinkStatus } from '#lib/api-client.ts';

  export type AlbumDetailStatus = AlbumLinkStatus | 'error';

  export function formatAlbumStatusLine(opts: {
    loadingDetail: boolean;
    linkStatus: AlbumDetailStatus;
    sourceLabels: readonly string[];
    completeness: { owned: number; total: number } | null;
  }): string {
    if (opts.loadingDetail || opts.linkStatus === 'pending') return 'Checking providers…';
    if (opts.linkStatus === 'error') return 'Could not check providers';
    if (opts.linkStatus === 'localOnly') return 'Local only';
    const parts = [
      opts.sourceLabels.length > 0 ? `Linked · ${opts.sourceLabels.join(', ')}` : 'Linked'
    ];
    if (opts.completeness) parts.push(`${opts.completeness.owned}/${opts.completeness.total}`);
    return parts.join(' · ');
  }

  export function albumStatusDotClass(opts: {
    wrongMatch: boolean;
    loadingDetail: boolean;
    linkStatus: AlbumDetailStatus;
  }): string | null {
    if (!opts.wrongMatch && !opts.loadingDetail && opts.linkStatus === 'linked') return null;
    if (opts.wrongMatch) return 'bg-destructive';
    if (opts.loadingDetail || opts.linkStatus === 'pending') return 'bg-muted-foreground-dim';
    if (opts.linkStatus === 'error') return 'bg-warning';
    return 'ring-muted-foreground ring-[1.5px] ring-inset';
  }

  export function albumSheetStatusValue(
    loadingDetail: boolean,
    linkStatus: AlbumDetailStatus
  ): string {
    if (loadingDetail || linkStatus === 'pending') return 'Checking providers…';
    if (linkStatus === 'error') return 'Could not check providers';
    if (linkStatus === 'linked') return 'Linked';
    return 'Local only';
  }

  export function albumMatchSectionFooter(
    loadingDetail: boolean,
    linkStatus: AlbumDetailStatus
  ): string | undefined {
    if (loadingDetail) return undefined;
    if (linkStatus === 'localOnly') {
      return 'No matching album was found on any provider — this album is only in your local library.';
    }
    if (linkStatus === 'error') {
      return 'Could not reach the server to check provider matches. Try again in a moment.';
    }
    return undefined;
  }

  export function runAlbumDetailLoad(opts: {
    fetchDetail: () => Promise<AlbumDetailResult>;
    onStart: () => void;
    onSuccess: (detail: AlbumDetailResult) => void;
    onError: () => void;
    onFinally: () => void;
  }): () => void {
    let cancelled = false;
    opts.onStart();
    void opts
      .fetchDetail()
      .then((detail) => {
        if (cancelled) return;
        opts.onSuccess(detail);
      })
      .catch(() => {
        if (!cancelled) opts.onError();
      })
      .finally(() => {
        if (!cancelled) opts.onFinally();
      });
    return () => {
      cancelled = true;
    };
  }
</script>

<script lang="ts">
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { albumGradeAnnouncement, albumProviderMatchAnnouncement } from '#lib/announcements.ts';
  import {
    Check,
    CheckSquare,
    ChevronRight,
    CircleCheck,
    Clock,
    Copy,
    Disc3,
    Download,
    Ellipsis,
    Eye,
    EyeOff,
    HardDrive,
    Heart,
    History,
    ListPlus,
    Loader2,
    Pause,
    Pencil,
    Play,
    RefreshCw,
    Search,
    Share,
    Sparkles,
    TriangleAlert,
    Users
  } from '@lucide/svelte';
  import { untrack } from 'svelte';
  import { page } from '$app/state';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import PlaybackEqualizer from '#lib/components/PlaybackEqualizer.svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import DownloadButton from '#lib/components/v2/DownloadButton.svelte';
  import DownloadStateBadge from '#lib/components/v2/DownloadStateBadge.svelte';
  import PlaybackActionBar from '#lib/components/v2/PlaybackActionBar.svelte';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import BulkTrackActionBar from '#lib/components/v2/BulkTrackActionBar.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
  import { activateTrack } from '#lib/components/v2/activate-track.ts';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { swipeRow } from '#lib/actions/swipe-row.ts';
  import { ADD_TO_QUEUE_ICON, queueSong } from '#lib/queue/queue-actions.ts';
  import { canTriggerCharacterShortcut } from '#lib/keyboard.ts';
  import { albumTint, coverTint } from '#lib/album-tint.ts';
  import { buildDisplayRows } from '#lib/album-rows.ts';
  import {
    formatDuration,
    formatFamily,
    formatFileSize,
    formatReleaseDate,
    formatTotalDuration
  } from '#lib/formatters.ts';
  import { SvelteSet } from 'svelte/reactivity';
  import {
    acquireCanonicalTrack,
    copyAlbumDossier,
    coverThumbUrl,
    fetchAlbumDetail,
    fetchSongProvenance,
    gradeAlbum,
    awaitsReview,
    prettyProvider,
    rebuildAlbum,
    toPlayerSong,
    type AlbumQualityGradeView,
    type AlbumSummary,
    type AlbumTracklist,
    type ApiSong,
    type SongProvenance
  } from '#lib/api-client.ts';
  import { PROVENANCE_ICON } from '#lib/provenance.ts';
  import { VERDICT_DOT } from '#lib/quality-ui.ts';
  import { shareAlbumTarget, shareSheet } from '#lib/stores/share-sheet.svelte.ts';
  import { toast } from 'svelte-sonner';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { albumViewPrefs } from '#lib/stores/album-view-prefs.svelte.ts';
  import { playerStore, type StartQueueOptions } from '#lib/stores/player.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { tabMemory } from '#lib/stores/tab-memory.svelte.ts';
  import { createTrackSelection } from '#lib/track-selection.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { canBrowserDownload, triggerBrowserDownload } from '#lib/browser-download.ts';
  import { getAlbumDownloadUrl } from '#lib/media-urls.ts';
  import { downloadsStore } from '#lib/stores/downloads.svelte.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  type Props = {
    album: AlbumSummary | null;
    isLoading: boolean;
  };
  const { album, isLoading }: Props = $props();

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);
  // A desktop bar only shows Back when the page asks for it; a drill-in does (it replaced the old
  // hard-coded "All albums" pill, and goes wherever you came from — an artist, a shelf, Tracks).
  const desktopBack = $derived(
    compact ? undefined : tabMemory.backTarget(page.url, page.data.user)
  );

  const tint = $derived(album ? albumTint(album.artist, album.title) : null);
  const tracks = $derived(album?.songs ?? []);
  const canPlay = $derived(tracks.some((song) => offlineStore.canPlay(song.id)));

  // Back reads "Back to <this album>" from whatever is pushed on top of it.
  $effect(() => {
    if (album) tabMemory.setTitle(page.url, album.title);
  });

  /**
   * Who shared this album, or null when the current account owns it. Taken from the first track
   * that carries an attribution — an album is always one grantor's, since grant scoping never
   * mixes owners into a single album.
   */
  const sharedBy = $derived.by(() => {
    for (const track of tracks) {
      const grantor = songsStore.grantorOf(track);
      if (grantor) return grantor.displayName?.trim() || 'someone';
    }
    return null;
  });

  // Reconciled multi-provider canonical tracklist for this album, fetched lazily by album identity
  // (artist + title). `linkStatus` tells us whether the album is matched to a provider album
  // ("linked"), only in the local library ("localOnly"), or not yet checked ("pending"). When linked
  // we show every real track and grey out the ones the user is missing; otherwise we fall back to the
  // owned-only list below.
  let tracklist = $state<AlbumTracklist | null>(null);
  let linkStatus = $state<AlbumDetailStatus>('pending');
  // AI grade of whether this album was linked to the *correct* provider album.
  let albumGrade = $state<AlbumQualityGradeView | null>(null);
  let grading = $state(false);
  // True while the combined album-detail request is in flight, so the status row can say so
  // instead of letting the link state pop in.
  let loadingDetail = $state(false);
  // Bumped by the Album info sheet's "Try again" row to re-run the detail effect after a failure.
  let detailRetry = $state(0);
  // Set only when the user explicitly retries provider matching so background navigation loads stay quiet.
  let announceDetailResult = false;

  function retryDetail() {
    if (loadingDetail) return;
    announceDetailResult = true;
    liveAnnouncer.announce('Checking provider matches…', {
      politeness: 'polite',
      channel: 'album-provider-match'
    });
    detailRetry += 1;
  }
  // When true, collapse the tracklist to just the songs the user owns, hiding the greyed-out
  // canonical tracks they're missing. Toggle from the ⋯ menu or with the `H` key. Backed by
  // `albumViewPrefs` so the choice persists across albums (and reloads).
  const hideMissing = $derived(albumViewPrefs.hideMissing);
  // The ScrollArea viewport, so we can clamp scrollTop after the list shrinks (see below).
  let scrollViewport = $state<HTMLElement | null>(null);
  // The hero's album title: the nav bar's inline title fades in once it has scrolled under the bar.
  let heroTitleEl = $state<HTMLElement | null>(null);
  // What identifies the album we need the detail for. Kept apart from the fetching effect on
  // purpose: `album` is a *fresh object* after every songs-store refresh (the library rebuilds its
  // summaries from the song rows, and that store refetches on every pipeline progress tick), so an
  // effect reading `album` directly re-ran every few seconds on a page that never changed — which
  // blanked the status back to "Checking providers…" and re-requested the same detail. That was
  // the flicker.
  const detailParams = $derived.by(() => {
    if (!album) return null;
    const { artist, title } = album;
    if (!artist || !title) return null;
    // Built albums group by destination folder (AlbumSummary.key is that folder). Pass it so the
    // backend matches canonical tracks against exactly the songs this page lists — matching against
    // the wider tag-based set can annotate a track with an unbuilt duplicate the page doesn't show,
    // which renders as a false MISSING row while the built copy drops to the bonus tail.
    // A merged card spans several folders, so no single folder describes what's listed: fall back
    // to the tag-based set, which is the wider one and covers all of them.
    const singleFolder = album.folderKeys.length <= 1;
    const folder = singleFolder && album.songs.some((s) => s.destinationPath) ? album.key : null;
    return { artist, title, year: album.year ?? null, folder };
  });
  // A string `$derived` only notifies its readers when the value actually changes (`===`), so this
  // is the effect's whole dependency: it re-runs on real navigation and stays put through every
  // background refresh of the same album.
  const detailKey = $derived(
    detailParams
      ? [
          detailParams.artist,
          detailParams.title,
          detailParams.year ?? '',
          detailParams.folder ?? ''
        ].join('\u0000')
      : null
  );

  // One request on navigation fetches the tracklist + grade together, so link status and grade land
  // in the same tick (no two-step pop-in). Resets all three pieces up front so the next album starts
  // clean, and the cleanup guard drops a stale in-flight response.
  $effect(() => {
    const key = detailKey;
    void detailRetry;
    const shouldAnnounce = announceDetailResult;
    announceDetailResult = false;
    tracklist = null;
    linkStatus = 'pending';
    albumGrade = null;
    // The canonical-tracklist endpoints are owner-only; a friend's album page just renders the
    // owned tracks without link badges/grades instead of firing a guaranteed 403.
    if (!key || !isOwner) {
      loadingDetail = false;
      return;
    }
    // Read untracked: `detailKey` above is the dependency, and these are the same values it encodes.
    const { artist, title, year, folder } = untrack(() => detailParams)!;
    return runAlbumDetailLoad({
      fetchDetail: () => fetchAlbumDetail(artist, title, year, folder),
      onStart: () => {
        loadingDetail = true;
      },
      onSuccess: (d) => {
        tracklist = d.tracklist;
        linkStatus = d.status;
        albumGrade = d.grade;
        if (shouldAnnounce) {
          liveAnnouncer.announce(albumProviderMatchAnnouncement(d.status), {
            politeness: 'polite',
            channel: 'album-provider-match'
          });
        }
      },
      onError: () => {
        // Keep the owned-only fallback and unset grade, but exit the pending state so the UI stops
        // pulsing and offers a retry in the Album info sheet.
        linkStatus = 'error';
        if (shouldAnnounce) {
          liveAnnouncer.announce(albumProviderMatchAnnouncement('error'), {
            politeness: 'assertive',
            channel: 'album-provider-match'
          });
        }
      },
      onFinally: () => {
        loadingDetail = false;
      }
    });
  });

  /** Provider names that won the reconciliation, for the "Linked" status. */
  const sourceLabels = $derived(
    tracklist
      ? tracklist.sources.filter((s) => s.inWinningCluster).map((s) => prettyProvider(s.provider))
      : []
  );

  // ── how it got here ────────────────────────────────────────────────────────
  // Why these tracks are in the library at all — local files, a Spotify like, a playlist, or album
  // completion filling in around a track you had. Only your own albums: a shared album's history is
  // its owner's (the endpoint would answer empty anyway). Keyed on the id list as a string for the
  // same reason `detailKey` is: `album` is a fresh object on every songs-store refresh.
  const provenanceKey = $derived(
    album && !sharedBy
      ? album.songs
          .map((s) => s.id)
          .sort((a, b) => a - b)
          .join(',')
      : null
  );
  // Kept per album and not cleared on a refetch, so a track arriving mid-visit updates the row in
  // place instead of blinking it back to "Tracing…".
  let provenanceFor = $state<{ albumKey: string; data: SongProvenance } | null>(null);
  let provenanceError = $state<string | null>(null);
  let provenanceOpen = $state(false);
  let provenanceRetry = $state(0);
  const provenance = $derived(
    provenanceFor && provenanceFor.albumKey === album?.key ? provenanceFor.data : null
  );
  function retryProvenance() {
    provenanceRetry += 1;
  }
  $effect(() => {
    const key = provenanceKey;
    void provenanceRetry;
    provenanceError = null;
    if (!key) return;
    const albumKey = untrack(() => album?.key) ?? '';
    let cancelled = false;
    void fetchSongProvenance(key.split(',').map(Number))
      .then((data) => {
        if (!cancelled) provenanceFor = { albumKey, data };
      })
      .catch(() => {
        if (!cancelled) provenanceError = 'Could not work out how this album got here.';
      });
    return () => {
      cancelled = true;
    };
  });
  // Shown while it loads (so the tracklist does not jump when it lands), hidden if it fails or
  // there turned out to be nothing to say.
  const showProvenance = $derived(
    provenanceKey !== null && !provenanceError && (!provenance || Boolean(provenance.summary))
  );

  // Album provenance timeline, opened from the ⋯ menu.
  let timelineOpen = $state(false);
  // "Add to playlist…" for the whole album, in its track order. Every account has it — a member
  // makes playlists of what was shared with them.
  let addToPlaylistOpen = $state(false);
  // The admin status row's sheet: link state, completeness, the AI grade.
  let infoOpen = $state(false);
  // Album batch metadata + cover editor, opened from the ⋯ menu (owner-only).
  let editAlbumOpen = $state(false);

  async function gradeNow() {
    if (!album || grading) return;
    const graded = detailKey;
    grading = true;
    liveAnnouncer.announce(
      albumGrade?.graded ? 'Re-grading album match…' : 'Grading album match…',
      {
        politeness: 'polite',
        channel: 'album-grade'
      }
    );
    try {
      const r = await gradeAlbum(album.artist, album.title);
      if (graded !== detailKey) return; // another album is open by now
      albumGrade = {
        graded: true,
        verdict: r.verdict ?? undefined,
        score: r.score ?? undefined,
        summary: r.summary,
        issues: r.issues,
        gradedAtUtc: r.gradedAtUtc ?? undefined
      };
      liveAnnouncer.announce(albumGradeAnnouncement(albumGrade), {
        politeness: 'polite',
        channel: 'album-grade'
      });
    } catch {
      // grading endpoint returns 503 when unconfigured/disabled — leave the prior grade as-is.
      toast.error('Could not grade this album');
      liveAnnouncer.announce('Could not grade this album.', {
        politeness: 'assertive',
        channel: 'album-grade'
      });
    } finally {
      grading = false;
    }
  }

  async function copyDossier() {
    if (!album) return;
    try {
      await copyAlbumDossier(album.artist, album.title);
      toast.success('Copied album dossier to clipboard — paste into an AI assistant');
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Copy failed');
    }
  }

  async function copyText(text: string, what: string) {
    try {
      await navigator.clipboard.writeText(text);
      toast.success(`Copied the ${what}`);
    } catch {
      toast.error(`Could not copy the ${what}`);
    }
  }

  /** Copies the destination folder path — the closest a web app gets to "reveal in Finder". */
  function revealInDestination() {
    if (destinationFolder) void copyText(destinationFolder, 'destination folder path');
  }

  // Re-tag: re-queue this album's already-built tracks so the next build re-copies and re-tags their
  // destination files in place with the current tag-writing logic (album-identity reconciliation).
  // No re-enrichment. The outcome is a toast; the menu item shows the state while it lasts.
  let retagState = $state<'idle' | 'loading' | 'done' | 'error'>('idle');
  let retagMessage = $state<string | null>(null);
  let retagTimer: ReturnType<typeof setTimeout> | null = null;

  async function retagAlbum() {
    if (!album || retagState === 'loading') return;
    if (retagTimer) clearTimeout(retagTimer);
    retagState = 'loading';
    retagMessage = null;
    try {
      const res = await rebuildAlbum(album.artist, album.title);
      if (res.ok) {
        retagState = 'done';
        retagMessage =
          res.requeued > 0
            ? `Re-tagging ${res.requeued} track${res.requeued === 1 ? '' : 's'}…`
            : 'Nothing to re-tag yet';
        toast.success(retagMessage);
      } else {
        retagState = 'error';
        retagMessage = res.message;
        toast.error(retagMessage);
      }
    } catch (err) {
      retagState = 'error';
      retagMessage = err instanceof Error ? err.message : 'Re-tag failed';
      toast.error(retagMessage);
    } finally {
      retagTimer = setTimeout(() => {
        retagState = 'idle';
        retagMessage = null;
      }, 4000);
    }
  }

  // Account-to-account sharing (grants) and public links are an owner power; friends/demo get
  // neither (and no ⋯ at all — every item in it is an admin action).
  const isOwner = $derived(isAdmin(page.data.user));

  function openShare() {
    if (!album) return;
    const target = shareAlbumTarget(album);
    if (target) shareSheet.show(target);
  }

  const displayRows = $derived(buildDisplayRows(album?.songs, tracklist));

  /** Whether multiple discs are present, so we can show a disc prefix on track numbers. */
  const multiDisc = $derived(displayRows.some((r) => r.disc > 1));

  /** Number of canonical tracks the user is missing — drives the hide/show toggle's visibility. */
  const missingCount = $derived(displayRows.filter((r) => r.kind === 'missing').length);

  /** Rows actually rendered: all of them, or only owned ones when `hideMissing` is on. */
  const visibleRows = $derived(
    hideMissing ? displayRows.filter((r) => r.kind === 'owned') : displayRows
  );

  // Toggling hideMissing shrinks the list; clamp scrollTop so the viewport can't sit
  // parked in blank space below the (now shorter) content. Runs after the DOM is patched,
  // so scrollHeight reflects the new list.
  $effect(() => {
    void hideMissing;
    const vp = scrollViewport;
    if (!vp) return;
    const max = vp.scrollHeight - vp.clientHeight;
    if (vp.scrollTop > max) vp.scrollTop = Math.max(0, max);
  });

  const completeness = $derived.by(() => {
    const tl = tracklist;
    if (!tl || tl.totalCount === 0) return null;
    return {
      owned: tl.ownedCount,
      total: tl.totalCount,
      pct: Math.round((tl.ownedCount / tl.totalCount) * 100)
    };
  });

  /** `H` toggles hiding missing tracks — page-scoped, guarded by single-key shortcut prefs. */
  let bulkBar = $state<BulkTrackActionBar | undefined>(undefined);
  const ownedTracks = $derived(
    visibleRows
      .filter(
        (row): row is Extract<(typeof visibleRows)[number], { kind: 'owned' }> =>
          row.kind === 'owned'
      )
      .map((row) => row.song)
  );
  const ownedIndexById = $derived(new Map(ownedTracks.map((song, idx) => [song.id, idx])));
  const selection = createTrackSelection({
    tracks: () => ownedTracks,
    onBeforeEscapeClear: () => bulkBar?.handoffOnDismiss()
  });
  // A string, so a background refresh of the same album keeps the selection.
  const selectionAlbumKey = $derived(album?.key);
  $effect(() => {
    void selectionAlbumKey;
    untrack(() => selection.clear({ silent: true }));
  });

  function toggleSelectionMode() {
    if (selection.active) {
      bulkBar?.handoffOnDismiss();
      selection.clear();
    } else {
      selection.enterMode();
    }
  }

  function onKeydown(e: KeyboardEvent) {
    if (selection.handleKeydown(e)) return;
    if (!canTriggerCharacterShortcut(e)) return;
    if (e.key.toLowerCase() === 'h' && missingCount > 0) {
      e.preventDefault();
      albumViewPrefs.toggleHideMissing();
    }
  }

  // ── acquiring a missing track ───────────────────────────────────────────────
  // The manual counterpart to the album-completion sweep: it works with that switched off, which is
  // how you'd try the feature the first time. The queued track is stamped AlbumFill like any other,
  // so it shows up in Tracks and on this page, marked as album fill rather than something you asked for.
  const acquiring = new SvelteSet<number>();
  const acquired = new SvelteSet<number>();

  async function onAcquire(canonicalTrackId: number) {
    if (acquiring.has(canonicalTrackId) || acquired.has(canonicalTrackId)) return;
    acquiring.add(canonicalTrackId);
    try {
      await acquireCanonicalTrack(canonicalTrackId);
      acquired.add(canonicalTrackId);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not queue that track');
    } finally {
      acquiring.delete(canonicalTrackId);
    }
  }

  /** Web-search URL so the user can go find a track they're missing. */
  function findUrl(title: string): string {
    const q = `${album?.artist ?? ''} ${title}`.trim();
    return `https://www.google.com/search?q=${encodeURIComponent(q)}`;
  }

  // Selection drives the global song-detail store directly (its open state is the
  // single source of truth — no URL round-trip), so the highlight always matches
  // the open panel.
  const selectedTrackId = $derived(songDetail.isOpen ? (songDetail.target?.songId ?? null) : null);

  const currentlyPlaying = $derived.by(() => {
    const playing = playerStore.currentSong;
    if (!playing) return null;
    return tracks.find((t) => t.id === playing.id) ?? null;
  });

  /** Desktop row click: toggle the detail overlay for that song, with this album as context. */
  function selectTrack(s: ApiSong) {
    if (songDetail.isOpen && songDetail.target?.songId === s.id) {
      songDetail.close();
    } else {
      songDetail.open(s.id, album?.key);
    }
  }

  const shuffleScope = $derived(album ? shuffleScopes.album(album.key) : null);
  const playbackSource = $derived(
    album && shuffleScope
      ? {
          label: album.title,
          href: `/library?album=${encodeURIComponent(album.key)}`,
          shuffleScope
        }
      : undefined
  );

  /** Plays the album from `target`; never pauses (a tap, a menu's Play, the Play pill). */
  function playFrom(target: ApiSong, options?: StartQueueOptions) {
    if (!album) return;
    const queue = tracks.map((t) => toPlayerSong(t, album.artist));
    void playerStore.startQueue(
      queue,
      tracks.findIndex((t) => t.id === target.id),
      { ...options, source: playbackSource }
    );
  }

  /** A row tap: phones follow the tap rule (play from here / open the loaded song); desktop selects. */
  function onRowClick(s: ApiSong) {
    if (compact) activateTrack(s.id, () => playFrom(s), album?.key);
    else selectTrack(s);
  }

  // The pill reads Pause while one of this album's tracks is playing, so only then does it pause;
  // as Play it resumes that track — wherever it is loaded, the account's session on another device
  // included — else starts track 1, or a random track with the album's Shuffle on.
  function playAlbumStart() {
    if (!album || tracks.length === 0) return;
    if (playerStore.isPlaying && currentlyPlaying) playerStore.pause();
    else if (currentlyPlaying) playFrom(currentlyPlaying, { resumeIfLoaded: true });
    else playFrom(tracks[0], { shuffle: !!shuffleScope && playerStore.shuffleFor(shuffleScope) });
  }

  /** The desktop row's glyph shows Play/Pause for its own song, so it is the one that toggles. */
  function playTrack(s: ApiSong) {
    if (!album) return;
    const queue = tracks.map((t) => toPlayerSong(t, album.artist));
    void playerStore.playSong(
      toPlayerSong(s, album.artist),
      queue,
      tracks.findIndex((t) => t.id === s.id),
      playbackSource
    );
  }

  function trackBitrateLabel(s: ApiSong): string {
    const ext = (s.extension ?? '').replace(/^\./, '').toUpperCase();
    if (s.bitRate && s.bitRate > 0) {
      return ext ? `${ext} ${s.bitRate}kbps` : `${s.bitRate} kbps`;
    }
    return ext || '—';
  }

  /** Stored match confidence, or null when the pipeline never recorded one — never invented. */
  function trackMatchValue(s: ApiSong): number | null {
    if (typeof s.matchConfidence !== 'number') return null;
    return Math.max(0, Math.min(1, s.matchConfidence));
  }

  const destinationFolder = $derived.by(() => {
    const first = album?.songs[0];
    if (!first?.destinationPath) return null;
    const idx = first.destinationPath.lastIndexOf('/');
    return idx > 0 ? first.destinationPath.slice(0, idx) : first.destinationPath;
  });

  // ── hero text ───────────────────────────────────────────────────────────────
  /** "FLAC" when every track shares one family, nothing when they are mixed. */
  const formatLabel = $derived.by(() => {
    const families = new Set(tracks.map((s) => formatFamily(s.extension)));
    if (families.size !== 1) return null;
    const [family] = families;
    return family === 'OTHER' ? null : family;
  });
  const genreLabel = $derived(album?.genre?.split(';')[0]?.trim() || null);
  const heroMeta = $derived(
    [genreLabel, album?.year != null ? String(album.year) : null, formatLabel]
      .filter(Boolean)
      .join(' · ')
  );

  // The admin status row: one line that says whether the album is linked, to what, and how
  // complete it is; the sheet behind it holds the rest.
  const statusLine = $derived(
    formatAlbumStatusLine({ loadingDetail, linkStatus, sourceLabels, completeness })
  );
  const wrongMatch = $derived(Boolean(albumGrade?.graded && albumGrade.verdict === 'Wrong'));
  const statusDotClass = $derived(albumStatusDotClass({ wrongMatch, loadingDetail, linkStatus }));

  // A subtle wash of the album's own colour behind the art, the way Apple Music lets a record colour
  // its page. The colour is read off the cover itself (album-tint.ts `coverTint`: an 8×8 average
  // of a small thumbnail); the deterministic hash tint stands in when the image can't be read. It
  // fades IN from the page background rather than starting at the top edge: in the installed app
  // the status bar is painted the page colour, and a wash that began under it met a flat strip.
  const washThumb = $derived(album?.coverUrl ? coverThumbUrl(album.coverUrl, 64) : null);
  let coverWash = $state<{ url: string; color: string | null } | null>(null);
  $effect(() => {
    const url = washThumb;
    if (!url) return;
    let cancelled = false;
    void coverTint(url).then((color) => {
      if (!cancelled) coverWash = { url, color };
    });
    return () => {
      cancelled = true;
    };
  });
  // Nothing until the cover has been read (or there is none to read), so the page never shows the
  // hashed colour and then swaps it for the cover's; the layer fades in once the colour is known.
  const washReady = $derived(!washThumb || coverWash?.url === washThumb);
  const heroWash = $derived.by(() => {
    if (!tint || !washReady) return '';
    const fromCover = washThumb ? coverWash?.color : null;
    const from = fromCover ?? tint.from;
    const to = fromCover ?? tint.to;
    // The strength is a CSS variable (--album-wash, set per theme below): a dark tint at full
    // dark-mode strength turns a white page muddy, so light mode washes at a lighter mix.
    return `linear-gradient(180deg, transparent 0, color-mix(in oklch, ${from} var(--album-wash), transparent) 28%, color-mix(in oklch, ${to} 16%, transparent) 62%, transparent 100%)`;
  });

  // ── rows ───────────────────────────────────────────────────────────────────
  type RowMenu = { openAt: (point: LongPressPoint) => void };
  const menus: Record<number, RowMenu | undefined> = {};
  function onRowContextMenu(e: MouseEvent, id: number) {
    e.preventDefault();
    menus[id]?.openAt({ x: e.clientX, y: e.clientY });
  }

  const albumArtistLower = $derived(album?.artist.toLowerCase() ?? '');
  const browserDownloadsEnabled = $derived(
    canBrowserDownload(page.data.user, offlineStore.canMutate)
  );
  function downloadAlbumZip() {
    if (!album) return;
    triggerBrowserDownload(getAlbumDownloadUrl(album.key));
  }
  /** A track's own artist, only where it differs from the album's (features, compilations). */
  function trackArtist(s: ApiSong): string | null {
    const artist = (s.artist ?? '').trim();
    return artist && artist.toLowerCase() !== albumArtistLower ? artist : null;
  }

  // The desktop table's columns follow the table's own width (an @container), not the viewport's:
  // with the sidebar open an iPad or a half-width window is "desktop" with ~530px to spare, where
  // the fixed columns once squeezed the titles out entirely. Title, duration and ⋯ always show;
  // Format joins at @xl, Size and Match at @3xl. Header and rows share this template.
  const DESKTOP_GRID = [
    'grid-cols-[28px_36px_minmax(0,1fr)_48px_32px]',
    '@xl:grid-cols-[28px_44px_minmax(0,1fr)_110px_56px_32px]',
    '@3xl:grid-cols-[28px_44px_minmax(0,1fr)_110px_80px_140px_60px_32px]'
  ].join(' ');
</script>

<svelte:window onkeydown={onKeydown} />

{#snippet downloadButton()}
  {#if album}
    <DownloadButton
      collection={{
        id: `album:${album.key}`,
        title: album.title,
        subtitle: album.artist,
        artwork: album.coverUrl
      }}
      songs={tracks}
    />
    {#if !downloadsStore.available && browserDownloadsEnabled && tracks.length > 0}
      <Button
        variant="gray"
        size="icon-lg"
        class="size-11 shrink-0 rounded-full"
        aria-label="Download {album.title} as ZIP"
        title="Download ZIP"
        onclick={downloadAlbumZip}
      >
        <Download class="size-5" aria-hidden="true" />
      </Button>
    {/if}
  {/if}
{/snippet}

{#snippet albumMenu()}
  <!-- Add to playlist… for everyone; then, for the admin, three groups: share · files · details. -->
  <LazyDropdownMenu>
    {#snippet trigger({ props })}
      <Button {...props} variant="ghost" size="icon" aria-label="More">
        <Ellipsis />
      </Button>
    {/snippet}
    {#snippet content(DropdownMenu)}
      <DropdownMenu.Content align="end" class="w-64 pointer-coarse:w-72">
        <DropdownMenu.Group>
          <DropdownMenu.Item
            onSelect={() => (addToPlaylistOpen = true)}
            disabled={tracks.length === 0}
          >
            <ListPlus /> Add to playlist…
          </DropdownMenu.Item>
          {#if browserDownloadsEnabled && tracks.length > 0}
            <DropdownMenu.Item onSelect={downloadAlbumZip}>
              <Download /> Download ZIP
            </DropdownMenu.Item>
          {/if}
        </DropdownMenu.Group>
        {#if isOwner}
          <DropdownMenu.Separator />
          <DropdownMenu.Group>
            <DropdownMenu.Item onSelect={openShare} disabled={tracks.length === 0}>
              <Share /> Share…
            </DropdownMenu.Item>
          </DropdownMenu.Group>
          <DropdownMenu.Separator />
          <DropdownMenu.Group>
            <DropdownMenu.Item
              onSelect={() => (editAlbumOpen = true)}
              disabled={tracks.length === 0}
            >
              <Pencil /> Edit album
            </DropdownMenu.Item>
            {#if destinationFolder}
              <!-- What Re-tag does used to be a hover tooltip; it is the item's second line now. -->
              <DropdownMenu.Item onSelect={retagAlbum} disabled={retagState === 'loading'}>
                {#if retagState === 'loading'}
                  <Loader2 class="animate-spin" />
                {:else}
                  <RefreshCw />
                {/if}
                <span class="flex min-w-0 flex-col">
                  <span>{retagState === 'loading' ? 'Re-tagging…' : 'Re-tag'}</span>
                  <span class="text-muted-foreground pointer-coarse:text-footnote text-xs">
                    Re-copy and re-tag the files in place
                  </span>
                </span>
              </DropdownMenu.Item>
            {/if}
            {#if linkStatus === 'linked'}
              <DropdownMenu.Item onSelect={copyDossier}>
                <Copy /> Copy dossier
              </DropdownMenu.Item>
            {/if}
            {#if destinationFolder}
              <DropdownMenu.Item onSelect={revealInDestination}>
                <HardDrive /> Copy destination path
              </DropdownMenu.Item>
            {/if}
          </DropdownMenu.Group>
          <DropdownMenu.Separator />
          <DropdownMenu.Group>
            <DropdownMenu.Item onSelect={() => (timelineOpen = true)}>
              <History /> Album timeline
            </DropdownMenu.Item>
            {#if missingCount > 0}
              <DropdownMenu.Item onSelect={() => albumViewPrefs.toggleHideMissing()}>
                {#if hideMissing}
                  <Eye /> Show {missingCount} missing
                {:else}
                  <EyeOff /> Hide {missingCount} missing
                {/if}
                <DropdownMenu.Shortcut>H</DropdownMenu.Shortcut>
              </DropdownMenu.Item>
            {/if}
            {#if linkStatus === 'linked'}
              <DropdownMenu.Item onSelect={gradeNow} disabled={grading}>
                <Sparkles />
                {grading ? 'Grading…' : albumGrade?.graded ? 'Re-grade match' : 'Grade match'}
              </DropdownMenu.Item>
            {/if}
          </DropdownMenu.Group>
        {/if}
      </DropdownMenu.Content>
    {/snippet}
  </LazyDropdownMenu>
{/snippet}

{#if !album}
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2 title="Album" largeTitle={false} back={desktopBack} />
    {#if isLoading}
      <div
        class="text-muted-foreground text-subheadline flex items-center justify-center p-8 md:text-sm"
      >
        Loading album…
      </div>
    {:else}
      <div class="flex flex-col items-center justify-center gap-3 px-8 py-16 text-center">
        <Disc3 class="text-muted-foreground-dim size-10" aria-hidden="true" />
        <p class="text-headline md:text-sm md:font-medium">Album not found in your library.</p>
        <Button variant="gray" href="/library" class="text-primary rounded-full">
          Back to all albums
        </Button>
      </div>
    {/if}
  </ScrollArea>
{:else}
  <ScrollArea bind:viewportRef={scrollViewport} class="min-h-0 flex-1">
    <!-- No large title: the hero below carries the album's name. The bar's inline title (still
         the page's <h1> for VoiceOver) stays hidden until the hero's heading scrolls under the bar,
         as in Apple Music, so the name never shows twice at rest. -->
    <PageToolbarV2
      title={album.title}
      largeTitle={false}
      collapseAfter={heroTitleEl}
      back={desktopBack}
    >
      {#snippet actions()}
        {#if ownedTracks.length > 0}
          {#if compact}
            <Button
              variant={selection.active ? 'secondary' : 'ghost'}
              size="sm"
              onclick={toggleSelectionMode}
              class="h-9 rounded-full px-3 text-xs font-medium"
            >
              {selection.active ? 'Done' : 'Select'}
            </Button>
          {:else}
            <Button
              variant={selection.active ? 'secondary' : 'ghost'}
              size="icon"
              aria-pressed={selection.active}
              aria-label="Select tracks"
              title="Select tracks"
              onclick={toggleSelectionMode}
            >
              <CheckSquare />
            </Button>
          {/if}
        {/if}
        {@render albumMenu()}
      {/snippet}
    </PageToolbarV2>

    <!-- Hero. Pulled up under the (transparent at rest) bar so the album's wash starts at the top
         of the page; the bar paints over it. -->
    <div class="album-wash relative isolate -mt-[49px] pt-[57px] md:-mt-12 md:pt-14">
      <div
        aria-hidden="true"
        data-mh-decor="wash"
        class="mh-crossfade pointer-events-none absolute inset-0 -z-10 transition-opacity duration-300 ease-out"
        style:background={heroWash}
        style:opacity={heroWash ? 1 : 0}
      ></div>
      <div
        class="flex flex-col items-center px-4 text-center md:flex-row md:items-end md:gap-7 md:px-7 md:text-left"
      >
        <div class="w-60 shrink-0 md:w-[232px]">
          <Cover
            artist={album.artist}
            title={album.title}
            coverUrl={album.coverUrl}
            size={240}
            corner={10}
            dprCap={3}
            class="aspect-square h-auto! w-full! shadow-[0_12px_32px_rgb(0_0_0/0.28)]!"
          />
        </div>
        <div
          class="mt-4 flex w-full min-w-0 flex-1 flex-col items-center md:mt-0 md:w-auto md:items-start"
        >
          <!-- Clamped: a real album title can run to 400 characters (Fiona Apple's second), which
               wrapped to sixteen lines and pushed Play off a phone screen. The full title is the
               tooltip and the nav bar's. -->
          <h2
            bind:this={heroTitleEl}
            data-mh-hero-title=""
            title={album.title}
            class="text-title-2 md:text-title-1 line-clamp-4 max-w-full text-balance [overflow-wrap:anywhere] md:line-clamp-3 md:leading-tight"
          >
            {album.title}
          </h2>
          <!-- A text link grows its hit area to 44pt with a pseudo-element, not with padding. The
               truncation lives on an inner span: `truncate` on the link itself is overflow:hidden,
               which clipped its own pseudo-element back to the 26px line. -->
          <a
            href="/library?artist={encodeURIComponent(album.artist)}"
            class="text-title-3 text-primary relative mt-0.5 flex max-w-full font-normal after:absolute after:inset-x-0 after:-inset-y-2.5 after:content-[''] hover:underline md:text-lg"
          >
            <span class="block truncate">{album.artist}</span>
          </a>
          {#if heroMeta}
            <p class="text-footnote text-muted-foreground mt-1">{heroMeta}</p>
          {/if}
          {#if album.folderKeys.length > 1}
            <p
              class="text-footnote text-muted-foreground mt-0.5"
              title={album.folderKeys.join('\n')}
            >
              {album.folderKeys.length} editions merged
            </p>
          {/if}
          {#if sharedBy}
            <p class="text-footnote text-muted-foreground mt-0.5 inline-flex items-center gap-1">
              <Users class="size-3.5" aria-hidden="true" /> Shared by {sharedBy}
            </p>
          {/if}

          <!-- Play / Shuffle. Phone: two equal capsules (tint glyph + label). md+: the same
               treatment as Tracks and an artist — Play the prominent button. Play resumes the
               album track that is playing, else starts the album; its glyph shows the live state.
               Shuffle is the album's own remembered toggle, off until turned on. -->
          <PlaybackActionBar
            appearance={compact ? 'pill' : 'sm'}
            onplay={playAlbumStart}
            {shuffleScope}
            disabled={!canPlay}
            playing={Boolean(playerStore.isPlaying && currentlyPlaying)}
            trailing={downloadButton}
            class="mt-4"
          />

          {#if isOwner}
            <!-- Admin status row → the album info sheet (link, completeness, AI grade). -->
            <button
              type="button"
              data-mh-readout=""
              onclick={() => (infoOpen = true)}
              class="bg-secondary hover:bg-secondary-hover text-subheadline focus-visible:ring-ring mt-3 flex min-h-11 w-full max-w-full items-center gap-2 rounded-xl px-3 text-left focus-visible:ring-2 focus-visible:outline-hidden md:w-auto md:max-w-[min(100%,28rem)] md:text-sm"
            >
              {#if statusDotClass}
                <span aria-hidden="true" class={cn('size-2 shrink-0 rounded-full', statusDotClass)}
                ></span>
              {/if}
              <span class="min-w-0 flex-1 truncate">
                {statusLine}{#if wrongMatch}<span class="text-destructive-text">
                    · Likely wrong match
                  </span>{/if}
              </span>
              {#if tracklist?.trackCountContested}
                <TriangleAlert class="text-warning-text size-4 shrink-0" aria-hidden="true" /><span
                  class="sr-only"
                >
                  · Sources disagree on length
                </span>
              {/if}
              <ChevronRight class="text-muted-foreground-dim size-4 shrink-0" aria-hidden="true" />
            </button>
          {/if}

          {#if showProvenance}
            <!-- How it got here → the provenance sheet: which tracks came from where, and for an
                 album fill, the tracks you already had that started it. -->
            <button
              type="button"
              data-mh-readout=""
              onclick={() => (provenanceOpen = true)}
              disabled={!provenance}
              aria-label={provenance?.summary
                ? `How it got here: ${provenance.summary}`
                : undefined}
              class={cn(
                'bg-secondary hover:bg-secondary-hover text-subheadline focus-visible:ring-ring disabled:hover:bg-secondary flex min-h-11 w-full max-w-full items-center gap-2 rounded-xl px-3 text-left focus-visible:ring-2 focus-visible:outline-hidden md:w-auto md:max-w-[min(100%,28rem)] md:text-sm',
                isOwner ? 'mt-2' : 'mt-3'
              )}
            >
              {#if provenance?.primaryReason}
                {@const ReasonIcon = PROVENANCE_ICON[provenance.primaryReason]}
                <ReasonIcon class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
              {:else}
                <span
                  aria-hidden="true"
                  class="bg-muted-foreground-dim mx-1 size-2 shrink-0 rounded-full"
                ></span>
              {/if}
              <!-- Two lines rather than an ellipsis: the tail ("· 16 filled in") is the part
                   that answers the question. -->
              <span
                class={cn(
                  'line-clamp-2 min-w-0 flex-1 py-2',
                  !provenance && 'text-muted-foreground'
                )}
              >
                {provenance?.summary ?? 'Tracing how it got here…'}
              </span>
              <ChevronRight class="text-muted-foreground-dim size-4 shrink-0" aria-hidden="true" />
            </button>
          {/if}
        </div>
      </div>
    </div>

    <!-- Track list -->
    {#if compact}
      <ol data-mh-tray-list="" class="mt-4" aria-label="Tracks">
        {#each visibleRows as row, ri (row.key)}
          {@const numLabel = multiDisc ? `${row.disc}.${row.n}` : String(row.n)}
          {@const separated = ri < visibleRows.length - 1}
          {#if row.kind === 'owned'}
            {@const song = row.song}
            {@const ownedIndex = ownedIndexById.get(song.id) ?? 0}
            {@const unavailable = !offlineStore.canPlay(song.id)}
            {@const isLoaded = playerStore.currentSong?.id === song.id}
            {@const isChecked = selection.isSelected(song.id)}
            {@const selecting = selection.active}
            {@const artist = trackArtist(song)}
            {@const needsReview = awaitsReview(song)}
            <li
              use:longpress={{ onlongpress: (p) => menus[song.id]?.openAt(p), disabled: selecting }}
              use:swipeRow={{
                side: 'leading',
                tone: 'primary',
                icon: ADD_TO_QUEUE_ICON,
                disabled: unavailable || selecting,
                onswipe: () => queueSong(song)
              }}
              oncontextmenu={(e) => {
                if (selecting) return;
                onRowContextMenu(e, song.id);
              }}
              class={cn(
                'has-[[data-row-main]:active]:bg-accent relative flex min-h-12 items-center pr-1 transition-colors duration-100',
                unavailable && !selecting && 'cursor-default opacity-50 grayscale',
                isChecked && 'bg-primary/12',
                separated &&
                  "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[60px] after:h-(--hairline) after:content-['']"
              )}
            >
              <button
                type="button"
                data-row-main=""
                disabled={unavailable && !selecting}
                title={unavailable ? 'Not downloaded' : undefined}
                onclick={(e) => {
                  if (selection.handleRowClick(song.id, ownedIndex, e)) return;
                  onRowClick(song);
                }}
                aria-current={isLoaded ? 'true' : undefined}
                aria-pressed={selecting ? isChecked : undefined}
                class="focus-visible:ring-ring flex min-h-12 min-w-0 flex-1 items-center gap-3 py-2 pl-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset"
              >
                {#if selecting}
                  <span
                    aria-hidden="true"
                    class={cn(
                      'grid size-5 shrink-0 place-items-center rounded-full border transition-colors',
                      isChecked
                        ? 'border-primary bg-primary text-primary-foreground'
                        : 'border-muted-foreground/50 bg-transparent'
                    )}
                  >
                    {#if isChecked}
                      <Check class="size-3 stroke-[3]" />
                    {/if}
                  </span>
                {/if}
                <span
                  class="text-body text-muted-foreground grid w-8 shrink-0 place-items-center tabular-nums"
                >
                  {#if isLoaded}
                    <PlaybackEqualizer
                      playing={playerStore.isPlaying}
                      class="text-primary pointer-events-none [--mh-eq-bar-width:3px] [--mh-eq-height:14px]"
                    />
                  {:else}
                    {numLabel}
                  {/if}
                </span>
                <span class="flex min-w-0 flex-1 flex-col">
                  <!-- The heart LEADS the title here — most album rows have no second line for it
                       to lead, as it does in Tracks (TrackRowText). -->
                  <span class="flex min-w-0 items-center gap-1.5">
                    {#if songsStore.likedAtOf(song)}
                      <Heart
                        class="text-primary size-3.5 shrink-0"
                        fill="currentColor"
                        role="img"
                        aria-label="In favourites"
                      />
                    {/if}
                    <DownloadStateBadge songId={song.id} />
                    <span class={cn('text-body truncate', isLoaded && 'text-primary')}>
                      {#if isLoaded}<span class="sr-only">Now playing, </span>{/if}{(
                        song.title ?? song.fileName
                      ).trim() || song.fileName}
                    </span>
                  </span>
                  {#if artist || needsReview}
                    <span
                      class="text-subheadline text-muted-foreground flex min-w-0 items-center gap-1.5"
                    >
                      {#if needsReview}<Badge variant="warning" glass={false} class="shrink-0">
                          Review
                        </Badge>{/if}
                      {#if artist}<span class="truncate">{artist}</span>{/if}
                    </span>
                  {/if}
                  {#if isLoaded}<span class="sr-only">. Opens Now Playing</span>{/if}
                </span>
              </button>
              {#if !selecting}
                <TrackRowMenu
                  bind:this={() => menus[song.id], (m) => (menus[song.id] = m)}
                  {song}
                  albumKey={album.key}
                  showAlbum={false}
                  onplay={() => playFrom(song)}
                  onselect={() => selection.enterMode(song.id, ownedIndex)}
                />
              {/if}
            </li>
          {:else}
            <!-- A canonical track you're missing: said in words, not only by a dimmer colour. -->
            <li
              class={cn(
                'relative flex min-h-12 items-center gap-3 py-2 pr-1 pl-4',
                separated &&
                  "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-[60px] after:h-(--hairline) after:content-['']"
              )}
            >
              <span
                class="text-body text-muted-foreground-dim w-8 shrink-0 text-center tabular-nums"
              >
                {numLabel}
              </span>
              <span class="flex min-w-0 flex-1 flex-col">
                <span class="text-body text-muted-foreground truncate">{row.title}</span>
                <!-- Words, not only a dimmer colour; two lines rather than a cut-off sentence. -->
                <span class="text-subheadline text-muted-foreground-dim line-clamp-2">
                  {row.contested ? 'Bonus? Not on every source' : 'Not in library'}
                </span>
              </span>
              {#if offersMusicSources() && row.canonicalTrackId != null}
                {@const id = row.canonicalTrackId}
                {#if acquired.has(id)}
                  <!-- Done: a resting confirmation, not a dimmed disabled button. -->
                  <span class="text-subheadline inline-flex shrink-0 items-center gap-1 px-1">
                    <CircleCheck class="text-primary size-4" aria-hidden="true" /> Queued
                  </span>
                {:else}
                  <!-- A 28pt bordered capsule with a 44pt hit area. -->
                  <Button
                    variant="bordered"
                    size="sm"
                    busy={acquiring.has(id)}
                    onclick={() => onAcquire(id)}
                    class="relative h-7 shrink-0 rounded-full px-3 after:absolute after:-inset-2 after:content-['']"
                    aria-label={acquiring.has(id) ? `Queueing ${row.title}` : `Get ${row.title}`}
                  >
                    {#if acquiring.has(id)}
                      <Loader2 class="size-3.5 animate-spin" />
                    {:else}
                      Get
                    {/if}
                  </Button>
                {/if}
              {/if}
              {#if offersMusicSources()}
                <Button
                  variant="ghost"
                  size="icon"
                  href={findUrl(row.title)}
                  target="_blank"
                  rel="noopener noreferrer"
                  aria-label="Find {row.title} on the web"
                  class="text-muted-foreground size-11 shrink-0 rounded-full"
                >
                  <Search class="size-5" />
                </Button>
              {/if}
            </li>
          {/if}
        {/each}
      </ol>
    {:else}
      <div data-mh-tray-list="" class="@container px-4 pt-5 pb-2">
        <div
          data-mh-list-head=""
          class={cn(
            'border-border text-muted-foreground text-nav-xs grid items-center gap-4 border-b px-3 py-2 font-medium',
            DESKTOP_GRID
          )}
        >
          <button
            type="button"
            role="checkbox"
            aria-checked={selection.allSelected ? 'true' : selection.count > 0 ? 'mixed' : 'false'}
            aria-label="Select all tracks"
            disabled={ownedTracks.length === 0}
            onclick={() => (selection.allSelected ? selection.clear() : selection.selectAll())}
            class={cn(
              'focus-visible:ring-ring grid size-6 place-items-center rounded transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
              ownedTracks.length === 0 && 'opacity-40'
            )}
          >
            <span
              class={cn(
                'grid size-4 place-items-center rounded-[4px] border transition-colors',
                selection.allSelected || selection.count > 0
                  ? 'border-primary bg-primary text-primary-foreground'
                  : 'border-muted-foreground/50 hover:border-foreground bg-transparent'
              )}
            >
              {#if selection.allSelected}
                <Check class="size-3 stroke-[3]" aria-hidden="true" />
              {:else if selection.count > 0}
                <span class="bg-primary-foreground h-0.5 w-2 rounded-full"></span>
              {/if}
            </span>
          </button>
          <span class="text-right">#</span>
          <span>Title</span>
          <span class="hidden @xl:block">Format</span>
          <span class="hidden @3xl:block">Size</span>
          <span class="hidden @3xl:block">Match</span>
          <span class="text-right">
            <Clock class="-mt-0.5 inline size-3" aria-hidden="true" /><span class="sr-only">
              Duration
            </span>
          </span>
          <span aria-hidden="true"></span>
        </div>

        <div role="list" aria-label="Tracks">
          {#each visibleRows as row (row.key)}
            {@const numLabel = multiDisc ? `${row.disc}.${row.n}` : String(row.n)}
            {#if row.kind === 'owned'}
              {@const song = row.song}
              {@const ownedIndex = ownedIndexById.get(song.id) ?? 0}
              {@const isSelected = selectedTrackId === song.id}
              {@const isChecked = selection.isSelected(song.id)}
              {@const selecting = selection.active}
              {@const isRowHighlighted = isSelected || isChecked}
              {@const unavailable = !offlineStore.canPlay(song.id)}
              {@const isCurrentlyLoaded = playerStore.currentSong?.id === song.id}
              {@const isCurrentlyPlaying = isCurrentlyLoaded && playerStore.isPlaying}
              {@const matchValue = trackMatchValue(song)}
              {@const artist = trackArtist(song)}
              <div
                role="listitem"
                oncontextmenu={(e) => onRowContextMenu(e, song.id)}
                use:longpress={{
                  onlongpress: (p) => menus[song.id]?.openAt(p),
                  disabled: selecting
                }}
                class={cn(
                  'group relative grid cursor-pointer items-center gap-4 rounded-lg px-3 py-1.5 transition-colors',
                  DESKTOP_GRID,
                  'has-[[data-row-main]:active]:bg-accent hover:bg-accent',
                  unavailable && !selecting && 'cursor-default opacity-50 grayscale',
                  isRowHighlighted && 'bg-primary/12 hover:bg-primary/12',
                  isCurrentlyLoaded && 'text-primary'
                )}
              >
                <button
                  type="button"
                  role="checkbox"
                  aria-checked={isChecked}
                  aria-label="Select {(song.title ?? song.fileName).trim() || song.fileName}"
                  onclick={(e) => selection.handleCheckboxClick(song.id, ownedIndex, e)}
                  class={cn(
                    'focus-visible:ring-ring relative z-10 grid size-6 place-items-center rounded transition-opacity focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden',
                    selecting || isChecked
                      ? 'opacity-100'
                      : 'opacity-0 group-hover:opacity-100 pointer-coarse:opacity-100'
                  )}
                >
                  <span
                    class={cn(
                      'grid size-4 place-items-center rounded-[4px] border transition-colors',
                      isChecked
                        ? 'border-primary bg-primary text-primary-foreground'
                        : 'border-muted-foreground/50 hover:border-foreground bg-transparent'
                    )}
                  >
                    {#if isChecked}
                      <Check class="size-3 stroke-[3]" aria-hidden="true" />
                    {/if}
                  </span>
                </button>
                <span
                  class="text-muted-foreground relative z-10 grid h-full place-items-center text-right"
                >
                  <!-- Button first so the index/equalizer can hide off its `peer` focus state:
                       exactly one of the two is ever visible. The index/equalizer must stay
                       `pointer-events-none`: once hover fades it to `opacity-0` it becomes a
                       stacking context and paints *over* the absolutely positioned button, so
                       it would otherwise swallow the click. -->
                  <button
                    type="button"
                    disabled={unavailable}
                    onclick={() => playTrack(song)}
                    aria-label={isCurrentlyPlaying ? 'Pause track' : 'Play track'}
                    class={cn(
                      'peer focus-visible:ring-ring absolute inset-0 grid place-items-center rounded opacity-0 transition-[opacity,scale] duration-100 ease-out group-hover:opacity-100 focus-visible:opacity-100 focus-visible:ring-2 focus-visible:outline-hidden active:scale-[0.97] pointer-coarse:opacity-100',
                      isCurrentlyLoaded ? 'text-primary' : 'text-foreground'
                    )}
                  >
                    {#if isCurrentlyPlaying}
                      <Pause class="size-4" fill="currentColor" />
                    {:else}
                      <Play class="size-4" fill="currentColor" />
                    {/if}
                  </button>
                  {#if isCurrentlyLoaded}
                    <PlaybackEqualizer
                      playing={isCurrentlyPlaying}
                      class="text-primary pointer-events-none [--mh-eq-bar-width:3px] [--mh-eq-height:14px] group-hover:opacity-0 peer-focus-visible:opacity-0 pointer-coarse:opacity-0"
                    />
                  {:else}
                    <span
                      class="pointer-events-none text-sm tabular-nums transition-opacity group-hover:opacity-0 peer-focus-visible:opacity-0 pointer-coarse:opacity-0"
                    >
                      {numLabel}
                    </span>
                  {/if}
                </span>

                <div class="min-w-0">
                  <div class="flex min-w-0 items-center gap-1.5">
                    {#if songsStore.likedAtOf(song)}
                      <Heart
                        class="text-primary size-3 shrink-0"
                        fill="currentColor"
                        role="img"
                        aria-label="In favourites"
                      />
                    {/if}
                    <DownloadStateBadge songId={song.id} class="size-3" />
                    <button
                      type="button"
                      data-row-main=""
                      disabled={unavailable && !selecting}
                      title={unavailable ? 'Not downloaded' : undefined}
                      onclick={(e) => {
                        if (selection.handleRowClick(song.id, ownedIndex, e)) return;
                        selectTrack(song);
                      }}
                      aria-current={isCurrentlyLoaded ? 'true' : undefined}
                      aria-pressed={isRowHighlighted}
                      class={cn(
                        "focus-visible:ring-ring flex min-w-0 items-center rounded-sm text-left text-sm font-medium after:absolute after:inset-0 after:content-[''] focus-visible:ring-2 focus-visible:outline-hidden",
                        isCurrentlyLoaded && 'text-primary'
                      )}
                    >
                      <span class="truncate">
                        {#if isCurrentlyLoaded}<span class="sr-only">Now playing, </span>{/if}{(
                          song.title ?? song.fileName
                        ).trim() || song.fileName}
                      </span>
                    </button>
                  </div>
                  <div
                    class="text-muted-foreground mt-0.5 flex items-center gap-2 text-[0.71875rem]"
                  >
                    <span class="truncate">{artist ?? album.artist}</span>
                    {#if awaitsReview(song)}
                      <Badge
                        variant="warning"
                        glass={false}
                        class="min-h-0 px-1.5 py-px"
                        title="Match uncertain — needs review"
                      >
                        Review
                      </Badge>
                    {/if}
                    <!-- On hover or selection only, as in Tracks: at rest it was on nearly every row. -->
                    {#if song.hasSyncedLyrics}
                      <span
                        class={cn(
                          'bg-muted text-foreground text-nav-xs rounded px-1 py-px font-semibold opacity-0 transition-opacity group-hover:opacity-100 group-has-[:focus-visible]:opacity-100',
                          isSelected && 'opacity-100'
                        )}
                      >
                        LRC
                      </span>
                    {/if}
                  </div>
                </div>

                <span
                  class="text-muted-foreground text-nav-xs hidden truncate tabular-nums @xl:block"
                >
                  {trackBitrateLabel(song)}
                </span>
                <span class="text-muted-foreground text-nav-xs hidden tabular-nums @3xl:block">
                  {formatFileSize(song.fileSizeBytes)}
                </span>
                <span class="hidden items-center gap-2 @3xl:flex">
                  {#if matchValue != null}
                    <span
                      class="bg-secondary border-control-border h-1.5 flex-1 overflow-hidden rounded-full border"
                    >
                      <span
                        class="bg-muted-foreground block h-full rounded-full"
                        style="width: {matchValue * 100}%;"
                      ></span>
                    </span>
                    <span
                      class="text-muted-foreground text-nav-xs min-w-[28px] text-right tabular-nums"
                    >
                      {matchValue.toFixed(2)}
                    </span>
                  {:else}
                    <span
                      class="text-muted-foreground text-nav-xs flex-1 text-right"
                      title="No match confidence recorded for this track"
                    >
                      —
                    </span>
                  {/if}
                </span>
                <span class="text-muted-foreground text-nav-xs text-right tabular-nums">
                  {formatDuration(row.durationSeconds)}
                </span>

                <TrackRowMenu
                  bind:this={() => menus[song.id], (m) => (menus[song.id] = m)}
                  {song}
                  albumKey={album.key}
                  showAlbum={false}
                  onplay={() => playFrom(song)}
                  onselect={() => selection.enterMode(song.id, ownedIndex)}
                  class="relative z-10 size-8 opacity-0 group-hover:opacity-100 focus-visible:opacity-100 aria-expanded:opacity-100 pointer-coarse:opacity-100"
                />
              </div>
            {:else}
              <!-- Canonical track the user is missing — greyed out, with a way to go find it. -->
              <div
                role="listitem"
                class={cn('grid items-center gap-4 rounded-lg px-3 py-1.5', DESKTOP_GRID)}
              >
                <span aria-hidden="true"></span>
                <span class="text-muted-foreground-dim text-right text-sm tabular-nums">
                  {numLabel}
                </span>
                <div class="min-w-0">
                  <div class="flex min-w-0 items-center gap-2">
                    <span class="text-muted-foreground truncate text-sm font-medium">
                      {row.title}
                    </span>
                    <!-- Narrow table: the Missing / Bonus? tag rides with the title (its column is
                       hidden), so the state still reads in words. -->
                    <span
                      class="bg-muted text-foreground text-nav-xs shrink-0 rounded px-1.5 py-0.5 font-semibold @3xl:hidden"
                    >
                      {row.contested ? 'Bonus?' : 'Missing'}
                    </span>
                  </div>
                  {#if offersMusicSources()}
                    <div class="mt-0.5 flex items-center gap-1">
                      {#if row.canonicalTrackId != null}
                        {@const id = row.canonicalTrackId}
                        {#if acquired.has(id)}
                          <span class="inline-flex h-6 items-center gap-1 pr-2 text-xs">
                            <CircleCheck class="text-primary size-3.5" aria-hidden="true" /> Queued
                          </span>
                        {:else}
                          <Button
                            variant="ghost"
                            size="xs"
                            busy={acquiring.has(id)}
                            onclick={() => onAcquire(id)}
                            class="text-muted-foreground hover:text-primary -ml-2 h-6"
                            title="Queue this track for download"
                          >
                            {#if acquiring.has(id)}
                              <Loader2 class="animate-spin" /> Queueing…
                            {:else}
                              <Download /> Get this track
                            {/if}
                          </Button>
                        {/if}
                      {/if}
                      <Button
                        variant="ghost"
                        size="xs"
                        href={findUrl(row.title)}
                        target="_blank"
                        rel="noopener noreferrer"
                        class="text-muted-foreground hover:text-primary h-6"
                      >
                        <Search /> Find this track
                      </Button>
                    </div>
                  {/if}
                </div>
                <span class="text-muted-foreground-dim text-nav-xs hidden @xl:block">—</span>
                <span class="text-muted-foreground-dim text-nav-xs hidden @3xl:block">—</span>
                <span class="hidden items-center @3xl:flex">
                  <span
                    class="bg-muted text-foreground text-nav-xs rounded px-1.5 py-0.5 font-semibold"
                    title={row.contested
                      ? 'Only some providers list this track — it may be a bonus/edition-specific track'
                      : 'Not in your library'}
                  >
                    {row.contested ? 'Bonus?' : 'Missing'}
                  </span>
                </span>
                <span class="text-muted-foreground-dim text-nav-xs text-right tabular-nums">
                  {formatDuration(row.durationSeconds)}
                </span>
                <span></span>
              </div>
            {/if}
          {/each}
        </div>
      </div>
    {/if}

    <!-- Footer: the Apple Music summary line — "6 of 7 tracks · 21 min · 131 MB", the count and
         the completeness in one phrase — then the credits (only the fields that exist). -->
    <p class="text-footnote text-muted-foreground px-4 pt-4 tabular-nums md:px-7">
      {completeness && completeness.total > completeness.owned
        ? `${completeness.owned} of ${completeness.total} tracks`
        : `${album.trackCount} ${album.trackCount === 1 ? 'track' : 'tracks'}`}
      · {formatTotalDuration(album.durationSeconds)} · {formatFileSize(album.byteSize)}
    </p>
    <dl
      class="grid grid-cols-2 gap-x-6 gap-y-3 px-4 pt-4 pb-8 sm:grid-cols-3 md:grid-cols-4 md:px-7"
    >
      <div>
        <dt class="text-footnote text-muted-foreground">Released</dt>
        <dd class="text-subheadline md:text-nav">
          {formatReleaseDate(album.releaseDate ?? album.year)}
        </dd>
      </div>
      <div>
        <dt class="text-footnote text-muted-foreground">Genre</dt>
        <dd class="text-subheadline md:text-nav">{album.genre ?? '—'}</dd>
      </div>
      {#if album.label}
        <div>
          <dt class="text-footnote text-muted-foreground">Label</dt>
          <dd class="text-subheadline md:text-nav">{album.label}</dd>
        </div>
      {/if}
      {#if album.catalogNumber}
        <div>
          <dt class="text-footnote text-muted-foreground">Catalog #</dt>
          <dd class="text-subheadline font-mono md:text-xs">{album.catalogNumber}</dd>
        </div>
      {/if}
      {#if album.upc}
        <div>
          <dt class="text-footnote text-muted-foreground">Barcode</dt>
          <dd class="text-subheadline font-mono md:text-xs">{album.upc}</dd>
        </div>
      {/if}
      <div class="col-span-2 min-w-0 sm:col-span-1">
        <dt class="text-footnote text-muted-foreground">MusicBrainz ID</dt>
        <dd class="min-w-0">
          {#if album.musicBrainzReleaseId}
            {@const mbid = album.musicBrainzReleaseId}
            <!-- IDs are for copying: tap to copy, the whole line is the target. -->
            <button
              type="button"
              onclick={() => copyText(mbid, 'MusicBrainz ID')}
              class="text-muted-foreground hover:text-foreground relative flex max-w-full items-center gap-1.5 font-mono text-xs after:absolute after:inset-x-0 after:-inset-y-3.5 after:content-['']"
              aria-label="Copy MusicBrainz ID {mbid}"
            >
              <span class="truncate">{mbid}</span>
              <Copy class="size-3.5 shrink-0" aria-hidden="true" />
            </button>
          {:else}
            <span class="text-muted-foreground font-mono text-xs">—</span>
          {/if}
        </dd>
      </div>
      {#if destinationFolder}
        <div class="col-span-2 min-w-0 sm:col-span-3 md:col-span-4">
          <dt class="text-footnote text-muted-foreground">Destination</dt>
          <dd class="min-w-0">
            <button
              type="button"
              onclick={revealInDestination}
              class="text-muted-foreground hover:text-foreground relative flex max-w-full items-center gap-1.5 text-left font-mono text-xs after:absolute after:inset-x-0 after:-inset-y-3.5 after:content-['']"
              aria-label="Copy destination folder path {destinationFolder}"
            >
              <HardDrive class="size-3.5 shrink-0" aria-hidden="true" />
              <span class="break-all">{destinationFolder}</span>
            </button>
          </dd>
        </div>
      {/if}
    </dl>
  </ScrollArea>

  <LazyOverlay
    active={timelineOpen}
    load={() => import('#lib/components/file-browser/AlbumTimelineDialog.svelte')}
    onError={() => (timelineOpen = false)}
  >
    {#snippet children(AlbumTimelineDialogView)}
      <AlbumTimelineDialogView bind:open={timelineOpen} artist={album.artist} album={album.title} />
    {/snippet}
  </LazyOverlay>

  <LazyOverlay
    active={provenanceOpen}
    load={() => import('#lib/components/file-browser/ProvenanceSheet.svelte')}
    onError={() => (provenanceOpen = false)}
  >
    {#snippet children(ProvenanceSheetView)}
      <ProvenanceSheetView
        bind:open={provenanceOpen}
        {provenance}
        loading={!provenance && !provenanceError}
        error={provenanceError}
        onRetry={retryProvenance}
        canManage={isOwner && offersMusicSources()}
      />
    {/snippet}
  </LazyOverlay>

  <LazyOverlay
    active={addToPlaylistOpen}
    load={() => import('#lib/components/v2/AddToPlaylistSheet.svelte')}
    onError={() => (addToPlaylistOpen = false)}
  >
    {#snippet children(AddToPlaylistSheetView)}
      <AddToPlaylistSheetView
        bind:open={addToPlaylistOpen}
        songIds={tracks.map((t) => t.id)}
        label={album.title}
      />
    {/snippet}
  </LazyOverlay>

  {#if isOwner}
    <LazyOverlay
      active={editAlbumOpen}
      load={() => import('#lib/components/v2/EditAlbumSheet.svelte')}
      onError={() => (editAlbumOpen = false)}
    >
      {#snippet children(EditAlbumSheetView)}
        <EditAlbumSheetView bind:open={editAlbumOpen} {album} />
      {/snippet}
    </LazyOverlay>

    <!-- Album info: what the status row summarises. Provider link, completeness, the AI grade
         (tap to re-grade), and the explanations that used to live in hover tooltips. -->
    <BottomSheet.Root bind:open={infoOpen} title="Album info">
      {#snippet trailing()}
        <BottomSheet.Action prominent onclick={() => (infoOpen = false)}>Done</BottomSheet.Action>
      {/snippet}
      <div class="flex flex-col gap-6 pt-2">
        <GroupedList.Section
          header="Match"
          footer={albumMatchSectionFooter(loadingDetail, linkStatus)}
        >
          <GroupedList.Row
            label="Status"
            value={albumSheetStatusValue(loadingDetail, linkStatus)}
          />
          {#if linkStatus === 'error'}
            <GroupedList.Row
              onclick={retryDetail}
              busy={loadingDetail}
              icon={RefreshCw}
              label="Try again"
              sublabel="Check provider matches for this album"
            />
          {/if}
          {#if linkStatus === 'linked' && sourceLabels.length > 0}
            <GroupedList.Row label="Providers" value={sourceLabels.join(', ')} />
          {/if}
          {#if tracklist?.trackCountContested}
            <GroupedList.Row
              icon={TriangleAlert}
              iconClass="bg-warning/15 text-warning-text"
              label="Sources disagree on length"
              sublabel="Providers list different track counts for this album."
            />
          {/if}
          {#if completeness}
            <GroupedList.Row
              label="Complete"
              value="{completeness.owned} of {completeness.total} · {completeness.pct}%"
            >
              <span
                class="bg-secondary mt-1.5 block h-1 w-full max-w-60 overflow-hidden rounded-full"
              >
                <span
                  class="bg-primary block h-full rounded-full"
                  style="width: {completeness.pct}%"
                ></span>
              </span>
            </GroupedList.Row>
          {/if}
        </GroupedList.Section>

        {#if linkStatus === 'linked'}
          <GroupedList.Section
            header="AI grade"
            footer={albumGrade?.graded && albumGrade.summary ? albumGrade.summary : undefined}
          >
            {#if albumGrade?.graded && albumGrade.verdict}
              <GroupedList.Row
                onclick={gradeNow}
                busy={grading}
                label="Match: {albumGrade.verdict}{albumGrade.score != null
                  ? ` · ${albumGrade.score}`
                  : ''}"
                sublabel={grading ? 'Grading…' : 'Tap to re-grade'}
              >
                {#snippet leading()}
                  <span class="grid size-[29px] place-items-center">
                    <span class={cn('size-2.5 rounded-full', VERDICT_DOT[albumGrade!.verdict!])}
                    ></span>
                  </span>
                {/snippet}
                {#snippet trailing()}
                  {#if grading}<Loader2 class="text-muted-foreground size-4 animate-spin" />{/if}
                {/snippet}
              </GroupedList.Row>
            {:else}
              <GroupedList.Row
                onclick={gradeNow}
                busy={grading}
                icon={Sparkles}
                label={grading ? 'Grading…' : 'Grade match'}
                sublabel="Ask the AI whether this is the right provider album"
              />
            {/if}
          </GroupedList.Section>
        {/if}
      </div>
    </BottomSheet.Root>
  {/if}

  <BulkTrackActionBar
    bind:this={bulkBar}
    {selection}
    totalCount={ownedTracks.length}
    fallbackFocus={() => heroTitleEl}
  />
{/if}

<style>
  .album-wash {
    --album-wash: 34%;
  }
  :global(.dark) .album-wash {
    --album-wash: 55%;
  }
</style>

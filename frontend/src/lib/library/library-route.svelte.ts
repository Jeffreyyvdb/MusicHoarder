import { untrack } from 'svelte';
import { page } from '$app/state';
import { toast } from 'svelte-sonner';
import { triggerEnrichmentScan } from '#lib/api/enrichment.ts';
import type { AlbumSummary, ApiSong, GroupSummary } from '#lib/api/songs.ts';
import type { BrowseFilterKey } from '#lib/browse-filter.ts';
import { toPlayerSong } from '#lib/media-urls.ts';
import { artistOf } from '#lib/track-list-view.svelte.ts';
import { canRequestMusic } from '#lib/auth/capabilities.ts';
import { formatCount } from '#lib/formatters.ts';
import {
  emptyLibraryState,
  type EmptyLibraryHandlers,
  type EmptyLibrarySurface
} from '#lib/library/empty-library-actions.ts';
import { replaceUrl } from '#lib/navigation/replace-url.ts';
import { isAnyUnreleasedSong, isUnreleasedSong } from '#lib/release-status.ts';
import { shuffleScopes } from '#lib/shuffle-prefs.ts';
import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
import { commandPalette } from '#lib/stores/command-palette.svelte.ts';
import { importListDialog } from '#lib/stores/import-list-dialog.svelte.ts';
import { formatGrantorNames } from '#lib/shared-with-me.ts';
import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
import { playerStore, type StartQueueOptions } from '#lib/stores/player.svelte.ts';
import { songDetail } from '#lib/stores/song-detail.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/**
 * Lightweight shared non-UI library route helpers extracted from LibraryV2 so `/library`,
 * `/artists`, and `/tracks` share store lifecycle, scan handling, deep-link consumption, playback
 * helpers, and sessionStorage wrappers without pulling in any heavy UI components.
 */

// Defensive sessionStorage wrappers — the (app) group is ssr=false, but guard against
// private-mode/quota errors so view state never breaks rendering.
export function sessionGet(key: string): string | null {
  try {
    return typeof window === 'undefined' ? null : sessionStorage.getItem(key);
  } catch {
    return null;
  }
}

export function sessionSet(key: string, value: string): void {
  try {
    if (typeof window !== 'undefined') sessionStorage.setItem(key, value);
  } catch {
    // best-effort; ignore quota / disabled-storage errors
  }
}

export type LibrarySearchView = 'albums' | 'artists' | 'tracks';

/** Persists a library view's search input in sessionStorage under `mh-lib-search:<view>`. */
export function createLibrarySearchQuery(view: LibrarySearchView) {
  const key = `mh-lib-search:${view}`;
  let value = $state(untrack(() => sessionGet(key)) ?? '');
  $effect(() => {
    sessionSet(key, value);
  });

  return {
    get value() {
      return value;
    },
    set value(next: string) {
      value = next;
    },
    clear() {
      value = '';
    }
  };
}

/** Strips `year`, `artist`, `genre`, `decade`, `format`, and arrival `q` from a URL in place. */
export function stripBrowseFilterParams(url: URL): void {
  url.searchParams.delete('year');
  url.searchParams.delete('artist');
  url.searchParams.delete('genre');
  url.searchParams.delete('decade');
  url.searchParams.delete('format');
  // It only seeds the search field on arrival; kept, it would overwrite what was typed since.
  url.searchParams.delete('q');
}

/** Clears `year`, `artist`, `genre`, `decade`, and `format` browse filter query parameters in place. */
export function clearBrowseFilter(): Promise<void> {
  const url = new URL(page.url.href);
  stripBrowseFilterParams(url);
  return replaceUrl(url.pathname + url.search);
}

/** Removes a single browse filter query parameter in place without discarding other active filters. */
export function removeBrowseFilterParam(key: BrowseFilterKey): Promise<void> {
  const url = new URL(page.url.href);
  url.searchParams.delete(key);
  // It only seeds the search field on arrival; kept, it would overwrite what was typed since.
  url.searchParams.delete('q');
  return replaceUrl(url.pathname + url.search);
}

/** Keeps the shared songs store live and revalidated for the lifetime of a library route. */
export function useSongsStoreLifecycle(): void {
  $effect(() => {
    songsStore.revalidate();
    songsStore.startLive();
    return () => songsStore.stopLive();
  });
}

/**
 * Lightweight scan-trigger controller shared by empty states that start an enrichment scan and
 * open the live pipeline overlay inline.
 */
export function createLibraryScanController() {
  let scanning = $state(false);

  async function runScan() {
    if (scanning) return;
    const opener =
      typeof document !== 'undefined' &&
      typeof HTMLElement !== 'undefined' &&
      document.activeElement instanceof HTMLElement &&
      document.activeElement !== document.body &&
      document.activeElement !== document.documentElement
        ? document.activeElement
        : null;
    scanning = true;
    try {
      const res = await triggerEnrichmentScan();
      if (res.ok) {
        pipelineOverlay.setOpen(true, { opener });
      } else {
        toast.error(res.message);
      }
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Failed to start library scan');
    } finally {
      scanning = false;
    }
  }

  return {
    scan: () => void runScan(),
    get scanning() {
      return scanning;
    }
  };
}

/**
 * Empty-library scan controller + localized empty state copy for one library view.
 */
export function createEmptyLibraryController(kind: EmptyLibrarySurface) {
  const scanController = createLibraryScanController();
  const canAddFromLink = $derived(canRequestMusic(page.data.user));

  const handlers = $derived<EmptyLibraryHandlers>({
    onScan: scanController.scan,
    scanning: scanController.scanning,
    onFindMusic: canAddFromLink ? () => commandPalette.setOpen(true) : undefined,
    onAddFromLink: canAddFromLink ? () => addLinkDialog.open() : undefined,
    onImportList: canAddFromLink ? () => importListDialog.open() : undefined
  });

  const copy = $derived(emptyLibraryState(page.data.user, kind, handlers));

  return {
    get copy() {
      return copy;
    },
    get handlers() {
      return handlers;
    },
    get scanning() {
      return scanController.scanning;
    }
  };
}

/**
 * Deep-link entry via `?song=` / `?track=` — consumed ONCE on load: open the global detail store,
 * then strip the param. The store's open state is the single source of truth thereafter (no ongoing
 * URL<->store sync, which can cycle), so closing/reopening the panel never touches the URL.
 */
export function useSongDeepLink(options?: { preserveAlbumContext?: () => boolean }): void {
  let consumedDeepLink = false;
  $effect(() => {
    if (songsStore.isLoading || consumedDeepLink) return;
    const raw = page.url.searchParams.get('song') ?? page.url.searchParams.get('track');
    if (!raw) return;
    consumedDeepLink = true;
    const id = Number.parseInt(raw, 10);
    if (!Number.isFinite(id)) return;
    const owningAlbum = songsStore.albums.find((a) => a.songs.some((s) => s.id === id));
    songDetail.open(id, owningAlbum?.key);
    const url = new URL(page.url.href);
    url.searchParams.delete('song');
    url.searchParams.delete('track');
    // Preserve the drilldown context for a ?song= link that carried no ?album=.
    if (owningAlbum && options?.preserveAlbumContext?.() && !page.url.searchParams.get('album')) {
      url.searchParams.set('album', owningAlbum.key);
    }
    void replaceUrl(url.pathname + url.search);
  });
}

/**
 * Persists and restores a grid/detail ScrollArea viewport's scrollTop per route (ignoring the
 * drill-in params) so Back from an album or artist returns to the same scroll position.
 */
export function useGridScrollRestoration(getViewport: () => HTMLElement | null): void {
  const scrollKey = $derived.by(() => {
    const u = new URL(page.url.href);
    for (const p of ['album', 'song', 'track']) u.searchParams.delete(p);
    return `mh-lib-scroll:${u.pathname}${u.search}`;
  });

  $effect(() => {
    const vp = getViewport();
    if (!vp) return;
    const key = scrollKey;
    const saved = Number(sessionGet(key) ?? '');
    if (saved > 0) {
      requestAnimationFrame(() => {
        // Only restore once the content is tall enough; otherwise the position
        // would clamp to 0 before the grid finishes laying out.
        if (vp.scrollHeight > vp.clientHeight) vp.scrollTop = saved;
      });
    }
    let saveTimer: ReturnType<typeof setTimeout> | null = null;
    const flush = () => {
      if (saveTimer) {
        clearTimeout(saveTimer);
        saveTimer = null;
      }
      sessionSet(key, String(Math.round(vp.scrollTop)));
    };
    const onScroll = () => {
      if (saveTimer) clearTimeout(saveTimer);
      saveTimer = setTimeout(flush, 150);
    };
    vp.addEventListener('scroll', onScroll, { passive: true });
    return () => {
      vp.removeEventListener('scroll', onScroll);
      if (saveTimer) flush();
    };
  });
}

/**
 * "Unreleased only" filter state shared across the Albums grid, Artist detail, and Artists grid.
 */
export function createUnreleasedFilter() {
  let unreleasedOnly = $state(untrack(() => sessionGet('mh-lib-unreleased-only')) === '1');
  $effect(() => {
    sessionSet('mh-lib-unreleased-only', unreleasedOnly ? '1' : '0');
  });

  const builtSongs = $derived(songsStore.builtSongs);
  // The filter spans both tiers, but they're counted apart for the menu's footnote — a tracker
  // saying "unreleased" is a far stronger claim than nothing having been found.
  const count = $derived(builtSongs.filter(isAnyUnreleasedSong).length);
  const trackerCount = $derived(builtSongs.filter(isUnreleasedSong).length);
  const likelyCount = $derived(count - trackerCount);
  const canFilter = $derived(count > 0);
  // Guard the stored preference: a library that no longer has unreleased tracks (or an API too old
  // to classify them) must not silently render as empty.
  const active = $derived(unreleasedOnly && canFilter);
  const releaseScoped = $derived(active ? builtSongs.filter(isAnyUnreleasedSong) : builtSongs);

  /** Resting explanation of the two tiers (the old hover tooltip, which a finger never reached). */
  const detail = $derived(
    likelyCount === 0
      ? `${trackerCount.toLocaleString()} confirmed by a community tracker`
      : `${trackerCount.toLocaleString()} confirmed by a tracker, ${likelyCount.toLocaleString()} with no catalog match`
  );

  return {
    get only() {
      return unreleasedOnly;
    },
    set only(value: boolean) {
      unreleasedOnly = value;
    },
    get count() {
      return count;
    },
    get canFilter() {
      return canFilter;
    },
    get active() {
      return active;
    },
    get detail() {
      return detail;
    },
    get releaseScoped() {
      return releaseScoped;
    }
  };
}

/**
 * Plays `list` from `from`, in the remembered shuffle state Tracks and every artist share. Never
 * pauses: every caller is labelled Play, or is a tap.
 */
export function playQueue(list: ApiSong[], from = 0, source?: StartQueueOptions['source']): void {
  void playerStore.startQueue(
    list.map((s) => toPlayerSong(s, artistOf(s))),
    from,
    { source }
  );
}

/**
 * A Play button: `list` from the top in its own order, or from a random song with Shuffle on.
 * For Tracks that is exactly what the list is showing, filters and sort included.
 */
export function playAll(list: ApiSong[], source?: StartQueueOptions['source']): void {
  void playerStore.startQueue(
    list.map((s) => toPlayerSong(s, artistOf(s))),
    0,
    { shuffle: playerStore.shuffleFor(shuffleScopes.library), source }
  );
}

export function albumHref(a: AlbumSummary): string {
  return `/library?album=${encodeURIComponent(a.key)}`;
}

export function artistHref(g: GroupSummary): string {
  return `/library?artist=${encodeURIComponent(g.key)}`;
}

/**
 * Who shared the rows on screen ("Alex", "Alex and Sam", "Alex and 2 others"), read from the last
 * songs fetch so it names whoever actually shared them. Empty for an account browsing only its
 * own music.
 */
export function formatSharedBySuffix(
  grantors: ReadonlyArray<{ displayName: string | null }>
): string {
  return grantors.length === 0 ? '' : ` · Shared by ${formatGrantorNames(grantors)}`;
}

export type LibraryDesktopMetaInput = {
  trackCount: number;
  artistCount: number;
  builtSongCount: number;
  songCount: number;
  isFriend: boolean;
  sharedBySuffix: string;
};

/**
 * Formats the desktop toolbar metadata line shared by Albums and Artists:
 * track count, artist count, optional admin enrichment percentage, and shared-by suffix.
 */
export function formatLibraryDesktopMeta({
  trackCount,
  artistCount,
  builtSongCount,
  songCount,
  isFriend,
  sharedBySuffix
}: LibraryDesktopMetaInput): string {
  const enrichedPct = builtSongCount === 0 ? null : (builtSongCount / Math.max(1, songCount)) * 100;
  const enriched = !isFriend && enrichedPct != null ? ` · ${enrichedPct.toFixed(1)}% enriched` : '';
  return `${formatCount(trackCount, 'track')} · ${formatCount(artistCount, 'artist')}${enriched}${sharedBySuffix}`;
}

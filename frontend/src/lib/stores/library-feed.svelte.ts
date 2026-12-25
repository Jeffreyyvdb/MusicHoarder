import {
  applyLibraryFeedPlayStats,
  buildLibraryFeedBase,
  buildLibraryPinned,
  type LibraryCollectionItem,
  type LibraryFeed,
  type LibraryFeedBase,
  type LibraryPinnedItem
} from '#lib/library-feed.ts';
import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/**
 * Per-role slice of the shared Library feed. Structural collection metadata (`base`), live play
 * recency (`items`), and liked counts / pinned rows (`likedCount`, `pinned`) are separate
 * `$derived`s behind stable getters so:
 * - standard heart taps update only `likedCount` and `pinned` without rebuilding `base` or
 *   invalidating `items`;
 * - track plays update only the indexed collection items in O(|playStats|) without rebuilding
 *   `base` or invalidating `pinned`.
 */
function createLibraryFeedSlice(isAdmin: boolean): {
  feed: LibraryFeed;
  readonly base: LibraryFeedBase;
} {
  const base = $derived(
    buildLibraryFeedBase({
      isAdmin,
      trackListSongs: songsStore.trackListSongs,
      albums: songsStore.albums,
      artists: songsStore.leadArtistGroups,
      genres: songsStore.genreGroups,
      decades: songsStore.decadeGroups,
      playlists: playlistsStore.playlists,
      songsById: songsStore.songsById
    })
  );

  const items = $derived(applyLibraryFeedPlayStats(base, songsStore.playsShown));
  const likedCount = $derived(songsStore.libraryCounts?.favourites ?? 0);
  const pinned = $derived(buildLibraryPinned(base, likedCount));

  return {
    feed: {
      get pinned(): LibraryPinnedItem[] {
        return pinned;
      },
      get items(): LibraryCollectionItem[] {
        return items;
      },
      get localTrackCount(): number {
        return base.localTrackCount;
      },
      get localNeedsReviewCount(): number {
        return base.localNeedsReviewCount;
      },
      get likedCount(): number {
        return likedCount;
      },
      get hasSynced(): boolean {
        return base.hasSynced;
      }
    },
    get base(): LibraryFeedBase {
      return base;
    }
  };
}

/**
 * The one Library feed that Your Library, the desktop sidebar and Home all read, so a desktop
 * page with the sidebar open walks the songs and playlists once per change, not once per
 * component. Admin and non-admin feeds differ (Local Files, Spotify Liked), so each is its own
 * lazy slice; only the one an account reads is ever built.
 */
class LibraryFeedStore {
  #admin = createLibraryFeedSlice(true);
  #member = createLibraryFeedSlice(false);

  feedFor(isAdmin: boolean): LibraryFeed {
    return (isAdmin ? this.#admin : this.#member).feed;
  }

  /** Structural base of the feed, unaffected by live play-stat overlays or standard likes. */
  baseFor(isAdmin: boolean): LibraryFeedBase {
    return (isAdmin ? this.#admin : this.#member).base;
  }
}

export const libraryFeedStore = new LibraryFeedStore();

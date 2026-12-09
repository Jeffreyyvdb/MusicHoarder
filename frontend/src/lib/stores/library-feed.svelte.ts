import { isAdmin } from '#lib/auth/capabilities.ts';
import {
  libraryFeedItems,
  pinnedItems,
  spotifyLikedSongs,
  type LibraryFeedItem,
  type PinnedItem
} from '#lib/library-feed.ts';
import type { NavAudience } from '#lib/nav.ts';
import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

/**
 * Your Library's rows, derived from the songs and playlists stores — the one source the Library
 * page, the desktop sidebar and the Home quick-resume grid read, so the three agree on every
 * count and order. Call it while a component initialises; the getters are reactive.
 */
export function createLibraryFeed(user: () => NavAudience) {
  const admin = $derived(isAdmin(user()));
  const items = $derived<LibraryFeedItem[]>(
    libraryFeedItems({
      playlists: playlistsStore.playlists,
      albums: songsStore.albums,
      artists: songsStore.leadArtistGroups,
      songsById: songsStore.songsById,
      lastPlayedOf: (s) => songsStore.playStatsOf(s).lastPlayedAtUtc,
      spotifyLiked: spotifyLikedSongs(songsStore.trackListSongs, admin)
    })
  );
  const pinned = $derived<PinnedItem[]>(
    pinnedItems({ trackListSongs: songsStore.trackListSongs, admin })
  );
  return {
    get admin() {
      return admin;
    },
    get items() {
      return items;
    },
    get pinned() {
      return pinned;
    },
    /** Start (or refresh) both stores' data. */
    load() {
      songsStore.revalidate();
      playlistsStore.revalidate();
    }
  };
}

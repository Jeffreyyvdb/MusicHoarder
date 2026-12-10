import { buildLibraryFeed, type LibraryFeed } from '#lib/library-feed.ts';
import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
import { songsStore } from '#lib/stores/songs.svelte.ts';

function build(isAdmin: boolean): LibraryFeed {
  // playsShown re-orders Recents as plays land.
  void songsStore.playsShown;
  return buildLibraryFeed({
    isAdmin,
    trackListSongs: songsStore.trackListSongs,
    albums: songsStore.albums,
    artists: songsStore.leadArtistGroups,
    playlists: playlistsStore.playlists,
    songsById: songsStore.songsById,
    playStatsOf: (s) => songsStore.playStatsOf(s),
    likedAtOf: (s) => songsStore.likedAtOf(s)
  });
}

/**
 * The one Library feed that Your Library, the desktop sidebar and Home all read, so a desktop
 * page with the sidebar open walks the songs and playlists once per change, not once per
 * component. Admin and non-admin feeds differ (Local Files, Spotify Liked), so each is its own
 * lazy derived; only the one an account reads is ever built.
 */
class LibraryFeedStore {
  #admin = $derived(build(true));
  #member = $derived(build(false));

  feedFor(isAdmin: boolean): LibraryFeed {
    return isAdmin ? this.#admin : this.#member;
  }
}

export const libraryFeedStore = new LibraryFeedStore();

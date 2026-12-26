import {
  decadeKeyForYear,
  discreteArtistsForSong,
  genresForSong,
  isLocalFile,
  isSpotifyLiked,
  type ApiSong
} from '#lib/api/songs.ts';
import { toPlayerSong } from '#lib/media-urls.ts';
import type { LibraryCollectionItem, LibraryPinnedItem } from '#lib/library-feed.ts';
import type { PlaybackSource } from '#lib/player-snapshot.ts';
import { shuffleScopes, type ShuffleScope } from '#lib/shuffle-prefs.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';
import { playlistSongs } from '#lib/stores/playlists.svelte.ts';

/** Any item rendered in "Your Library" (pinned virtual collections + interleaved collections). */
export type LibraryFeedItem = LibraryPinnedItem | LibraryCollectionItem;

/**
 * In-memory song slices used to resolve a library item's playable queue without network requests.
 * Kept as a plain parameter object so the resolver stays pure and trivially unit-testable.
 */
export type LibraryPlaybackContext = {
  /** The Tracks list's base (built songs + NeedsReview scanned local files). */
  trackListSongs: readonly ApiSong[];
  /** Lookup for joining playlist song ids in O(1). */
  songsById: ReadonlyMap<number, ApiSong>;
  /** Built songs used for resolving artist collections. */
  builtSongs: readonly ApiSong[];
  /** Live like-timestamp reader (e.g. `songsStore.likedAtOf`). */
  likedAtOf: (song: ApiSong) => string | null | undefined;
};

/** Everything `playerStore.startQueue` needs to play or shuffle a library item. */
export type ResolvedLibraryPlayback = {
  songs: PlayerSong[];
  source: PlaybackSource;
  shuffleScope: ShuffleScope;
};

const UNKNOWN_ARTIST = 'Unknown Artist';

function fallbackArtist(song: ApiSong): string {
  return (song.albumArtist ?? song.artist ?? '').trim() || UNKNOWN_ARTIST;
}

function songMatchesArtist(song: ApiSong, keyLower: string, labelLower: string): boolean {
  const lead = fallbackArtist(song).toLowerCase();
  if (lead === keyLower || lead === labelLower) return true;
  return discreteArtistsForSong(song).some((name) => {
    const lower = name.trim().toLowerCase();
    return lower === keyLower || lower === labelLower;
  });
}

/**
 * Remembered shuffle scope for a library item:
 * - albums: `album:<key>`
 * - playlists: `playlist:<id>`
 * - pinned collections, Spotify Liked, and artists: `library`
 */
function shuffleScopeForLibraryItem(item: LibraryFeedItem): ShuffleScope {
  switch (item.kind) {
    case 'album':
      return shuffleScopes.album(item.album.key);
    case 'playlist':
      return shuffleScopes.playlist(item.playlist.id);
    case 'pinned-liked':
    case 'pinned-local':
    case 'pinned-shared':
    case 'spotify-liked':
    case 'downloaded-songs':
    case 'artist':
    case 'genre':
    case 'decade':
      return shuffleScopes.library;
  }
}

/**
 * Fast O(1)-typical playability check for hiding quick-play overlays and disabling Play/Shuffle
 * menu items on empty collections without allocating a `PlayerSong[]` per row/card.
 */
export function hasPlayableLibraryTracks(
  item: LibraryFeedItem,
  ctx: Pick<LibraryPlaybackContext, 'songsById' | 'trackListSongs' | 'builtSongs'>
): boolean {
  switch (item.kind) {
    case 'pinned-liked':
    case 'pinned-local':
    case 'spotify-liked':
      return item.trackCount > 0 && ctx.trackListSongs.length > 0;
    case 'pinned-shared':
      return item.trackCount > 0 && ctx.builtSongs.length > 0;
    case 'playlist':
      return item.playlist.songIds.some((id) => ctx.songsById.has(id));
    case 'album':
      return item.album.songs.length > 0;
    case 'downloaded-songs':
      return item.songIds.some((id) => ctx.songsById.has(id));
    case 'artist':
      return item.artist.trackCount > 0 && ctx.builtSongs.length > 0;
    case 'genre':
      return item.genre.trackCount > 0 && ctx.builtSongs.length > 0;
    case 'decade':
      return item.decade.trackCount > 0 && ctx.builtSongs.length > 0;
  }
}

/**
 * Resolves a library item's playable tracks, `PlaybackSource`, and `ShuffleScope` strictly from
 * in-memory library slices.
 */
export function resolveLibraryPlayback(
  item: LibraryFeedItem,
  ctx: LibraryPlaybackContext
): ResolvedLibraryPlayback {
  const shuffleScope = shuffleScopeForLibraryItem(item);
  const source: PlaybackSource = {
    label: item.title,
    href: item.href,
    shuffleScope
  };
  const { likedAtOf } = ctx;

  switch (item.kind) {
    case 'pinned-liked': {
      const songs = ctx.trackListSongs
        .filter((song) => Boolean(likedAtOf(song)))
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'pinned-local': {
      const songs = ctx.trackListSongs
        .filter((song) => isLocalFile(song))
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'pinned-shared': {
      const songs = ctx.builtSongs
        .filter((song) => song.sharedByUserId)
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'playlist': {
      const songs = playlistSongs(item.playlist, ctx.songsById).map((song) =>
        toPlayerSong(song, fallbackArtist(song))
      );
      return { songs, source, shuffleScope };
    }
    case 'spotify-liked': {
      const songs = ctx.trackListSongs
        .filter((song) => isSpotifyLiked(song))
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'album': {
      const songs = item.album.songs.map((song) => toPlayerSong(song, item.album.artist));
      return { songs, source, shuffleScope };
    }
    case 'downloaded-songs': {
      const songs: PlayerSong[] = [];
      for (const id of item.songIds) {
        const song = ctx.songsById.get(id);
        if (song) songs.push(toPlayerSong(song, fallbackArtist(song)));
      }
      return { songs, source, shuffleScope };
    }
    case 'artist': {
      const keyLower = item.artist.key.trim().toLowerCase();
      const labelLower = item.artist.label.trim().toLowerCase();
      const songs = ctx.builtSongs
        .filter((song) => songMatchesArtist(song, keyLower, labelLower))
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'genre': {
      const target = item.genre.key.trim().toLowerCase();
      const songs = ctx.builtSongs
        .filter((song) => genresForSong(song).some((g) => g.toLowerCase() === target))
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
    case 'decade': {
      const target = item.decade.key.trim().toLowerCase();
      const songs = ctx.builtSongs
        .filter((song) => decadeKeyForYear(song.year) === target)
        .map((song) => toPlayerSong(song, fallbackArtist(song)));
      return { songs, source, shuffleScope };
    }
  }
}

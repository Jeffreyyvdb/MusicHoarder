import { getSongCoverUrl } from '#lib/media-urls.ts';
import type { ApiSong } from '#lib/api/songs.ts';
import type { ShareScope } from '#lib/share-links.ts';
import { artistOf, titleOf } from '#lib/track-list-view.svelte.ts';

/**
 * Unified "Share…" sheet state: one app-level sheet (ShareSheet, mounted lazily by the (app)
 * layout) opened from a song's ⋯ menu, an album's ⋯ menu, and Now Playing's ⋯ menu.
 */

export type ShareAlbumInfo = {
  title: string;
  artist: string;
};

export type ShareTarget = {
  scope: ShareScope;
  /** The song id (or first song id for an album) used when minting links or sending in chat. */
  songId?: number;
  /** The playlist id used when minting a live playlist share link. */
  playlistId?: number;
  /** Target ids searched by `findShareLink` (all album tracks for album scope, `[playlistId]` for playlist scope). */
  lookupSongIds: number[];
  /** Song, album, or playlist title shown in the sheet header card. */
  title: string;
  subtitle?: string | null;
  coverUrl?: string | null;
  /** Album info for library grants; null when a single track has no album or for playlists. */
  album?: ShareAlbumInfo | null;
  /** Opened from inside Now Playing (z-60): lifts the sheet and its child sheets to z-70. */
  nested?: boolean;
};

let item = $state<ShareTarget | null>(null);
let open = $state(false);
let openerEl: HTMLElement | null = null;

function captureOpener(): HTMLElement | null {
  if (typeof document === 'undefined') return null;
  // When opened from a DropdownMenu item, the active element is the menuitem (which unmounts
  // immediately); prefer the expanded trigger button if present.
  const active = document.activeElement;
  if (active instanceof HTMLElement && !active.closest('[role="menu"]')) {
    return active;
  }
  const expandedTrigger = document.querySelector<HTMLElement>(
    'button[aria-expanded="true"][aria-haspopup="menu"]'
  );
  return expandedTrigger ?? (active instanceof HTMLElement ? active : null);
}

export const shareSheet = {
  get item(): ShareTarget | null {
    return item;
  },
  get open(): boolean {
    return open;
  },
  set open(value: boolean) {
    open = value;
  },
  get opener(): HTMLElement | null {
    return openerEl;
  },
  show(next: ShareTarget): void {
    openerEl = captureOpener();
    item = next;
    open = true;
  },
  reset(): void {
    open = false;
    item = null;
    openerEl = null;
  }
};

/** Builds a ShareTarget for a single song. */
export function shareSongTarget(
  song: ApiSong,
  opts: { album?: ShareAlbumInfo | null; nested?: boolean } = {}
): ShareTarget {
  const albumTitle = song.album?.trim() || null;
  const defaultAlbum: ShareAlbumInfo | null = albumTitle
    ? {
        title: albumTitle,
        artist: (song.albumArtist ?? song.artist ?? '').trim() || artistOf(song)
      }
    : null;
  const { album: resolvedAlbum = defaultAlbum, nested } = opts;

  return {
    scope: 'song',
    songId: song.id,
    lookupSongIds: [song.id],
    title: titleOf(song),
    subtitle: song.artist ?? song.albumArtist ?? null,
    coverUrl: song.hasCoverArt ? getSongCoverUrl(song.id, 120) : null,
    album: resolvedAlbum,
    nested
  };
}

/** Builds a ShareTarget for an album, carried by its first track. Returns null if the album has no tracks. */
export function shareAlbumTarget(
  album: {
    title: string;
    artist: string;
    songs: readonly ApiSong[];
    coverUrl?: string | null;
  },
  opts: { nested?: boolean } = {}
): ShareTarget | null {
  const first = album.songs[0];
  if (!first) return null;
  return {
    scope: 'album',
    songId: first.id,
    lookupSongIds: album.songs.map((s) => s.id),
    title: album.title,
    subtitle: album.artist || null,
    coverUrl: first.hasCoverArt ? getSongCoverUrl(first.id, 120) : (album.coverUrl ?? null),
    album: { title: album.title, artist: album.artist },
    nested: opts.nested
  };
}

/** Builds a ShareTarget for a live playlist. Returns null if the playlist has no playable tracks. */
export function sharePlaylistTarget(
  playlist: {
    id: number;
    name: string;
    songs: readonly ApiSong[];
    subtitle?: string | null;
    coverUrl?: string | null;
  },
  opts: { nested?: boolean } = {}
): ShareTarget | null {
  const first = playlist.songs[0];
  if (!first) return null;
  const coverSong = playlist.songs.find((s) => s.hasCoverArt) ?? first;
  return {
    scope: 'playlist',
    playlistId: playlist.id,
    lookupSongIds: [playlist.id],
    title: playlist.name,
    subtitle: playlist.subtitle ?? null,
    coverUrl: coverSong.hasCoverArt
      ? getSongCoverUrl(coverSong.id, 120)
      : (playlist.coverUrl ?? null),
    album: null,
    nested: opts.nested
  };
}

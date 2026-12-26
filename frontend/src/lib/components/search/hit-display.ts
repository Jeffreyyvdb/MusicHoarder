import type { SearchHit } from '#lib/search/unified-search.ts';
import { hitName } from '#lib/search/unified-search.ts';
import { getArtistImageUrl } from '#lib/api/artist-images.ts';
import { rowCoverUrlForSong } from '#lib/api/songs.ts';
import { KIND_LABEL } from '#lib/artist-discography.ts';
import { playlistSubtitle } from '#lib/playlists.ts';

export type HitDisplay = {
  title: string;
  /** What it is: "Song", "EP", "Artist". */
  type: string;
  /** Who made it, or how much it holds; empty when there is nothing to say. */
  detail: string;
  /** The page it opens; null for a song, which plays. */
  href: string | null;
  coverUrl: string | null;
  explicit: boolean;
  /** Said of what the library has; null for the rest, and for a playlist, which is always the account's. */
  inLibrary: string | null;
};

/** How a search result reads, whichever source it is from. */
export function describeHit(hit: SearchHit): HitDisplay {
  const { name, by } = hitName(hit);
  const base = {
    title: name,
    detail: by,
    href: null,
    coverUrl: null,
    explicit: false,
    inLibrary: null
  };
  if (hit.from === 'catalog') {
    switch (hit.kind) {
      case 'song':
        return {
          ...base,
          type: 'Song',
          coverUrl: hit.track.coverUrl,
          explicit: hit.track.explicit
        };
      case 'album':
        return {
          ...base,
          type: KIND_LABEL[hit.album.kind],
          href: `/catalog/album/${hit.album.deezerId}`,
          coverUrl: hit.album.coverUrl,
          explicit: hit.album.explicit,
          inLibrary: hit.have
            ? `${hit.have} of ${hit.album.trackCount} songs in your library`
            : null
        };
      case 'artist':
        return {
          ...base,
          type: 'Artist',
          href: `/catalog/artist/${hit.artist.deezerId}`,
          coverUrl: hit.artist.pictureUrl
        };
    }
  }
  switch (hit.kind) {
    case 'song':
      return {
        ...base,
        type: 'Song',
        coverUrl: rowCoverUrlForSong(hit.song),
        inLibrary: 'In your library'
      };
    case 'album':
      return {
        ...base,
        type: 'Album',
        href: `/library?album=${encodeURIComponent(hit.album.key)}`,
        coverUrl: hit.album.coverUrl,
        inLibrary: 'In your library'
      };
    case 'artist':
      return {
        ...base,
        type: 'Artist',
        detail: `${hit.artist.trackCount} ${hit.artist.trackCount === 1 ? 'song' : 'songs'}`,
        href: `/library?artist=${encodeURIComponent(hit.artist.key)}`,
        coverUrl: getArtistImageUrl(hit.artist.label),
        inLibrary: 'In your library'
      };
    case 'playlist':
      return {
        ...base,
        type: 'Playlist',
        detail: playlistSubtitle(hit.playlist),
        href: `/playlists/${hit.playlist.id}`
      };
  }
}

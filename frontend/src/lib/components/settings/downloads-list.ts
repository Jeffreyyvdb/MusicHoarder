import {
  rowCoverUrlForSong,
  type AlbumSummary,
  type ApiSong,
  type LibraryPlaylist
} from '#lib/api-client.ts';
import { albumHref } from '#lib/library/last-played.ts';
import {
  FAVOURITES_COLLECTION_ID,
  PICKED_COLLECTION_ID,
  type DownloadLibrary
} from '#lib/native/downloads.ts';

export type DownloadCollectionKind = 'album' | 'playlist' | 'favourites' | 'songs';

export interface DownloadCollectionRow {
  id: string;
  kind: DownloadCollectionKind;
  title: string;
  subtitle: string;
  href: string;
  songCount: number;
  readyCount: number;
  waitingCount: number;
  failedCount: number;
  bytes: number;
  album: AlbumSummary | null;
  playlist: LibraryPlaylist | null;
  coverArtist: string;
  coverTitle: string;
  coverUrl: string | null;
}

export interface BuildDownloadCollectionRowsInput {
  library: DownloadLibrary;
  albums: readonly AlbumSummary[];
  playlists: readonly LibraryPlaylist[];
  songsById: ReadonlyMap<number, ApiSong>;
  estimateSongBytes: (song: ApiSong) => number;
}

const titleCollator = new Intl.Collator(undefined, { sensitivity: 'base' });
const idCollator = new Intl.Collator();

function formatSongCount(count: number): string {
  return count === 1 ? '1 song' : `${count.toLocaleString()} songs`;
}

function classifyCollection(id: string): DownloadCollectionKind {
  if (id === PICKED_COLLECTION_ID) return 'songs';
  if (id === FAVOURITES_COLLECTION_ID) return 'favourites';
  if (id.startsWith('playlist:')) return 'playlist';
  return 'album';
}

function hrefForCollection(id: string, kind: DownloadCollectionKind): string {
  switch (kind) {
    case 'songs':
      return '/tracks?f=downloaded';
    case 'favourites':
      return '/tracks?f=mh-liked';
    case 'playlist':
      return `/playlists/${encodeURIComponent(id.slice('playlist:'.length))}`;
    case 'album':
      return albumHref({ key: id.startsWith('album:') ? id.slice('album:'.length) : id });
  }
}

/**
 * Builds the Settings Downloads per-collection storage list, sorted largest byte usage first.
 * Uses native per-song `bytes` when present and falls back to `estimateSongBytes` on older iOS
 * builds that omit per-song byte counts.
 */
export function buildDownloadCollectionRows(
  input: BuildDownloadCollectionRowsInput
): DownloadCollectionRow[] {
  const { library, albums, playlists, songsById, estimateSongBytes } = input;
  const albumsByKey = new Map(albums.map((album) => [album.key, album]));
  const playlistsById = new Map(playlists.map((playlist) => [String(playlist.id), playlist]));

  const rows: DownloadCollectionRow[] = library.collections.map((collection) => {
    const kind = classifyCollection(collection.id);
    const albumKey = collection.id.startsWith('album:')
      ? collection.id.slice('album:'.length)
      : null;
    const playlistId = collection.id.startsWith('playlist:')
      ? collection.id.slice('playlist:'.length)
      : null;
    const album = albumKey ? (albumsByKey.get(albumKey) ?? null) : null;
    const playlist = playlistId ? (playlistsById.get(playlistId) ?? null) : null;

    let bytes = 0;
    let readyCount = 0;
    let waitingCount = 0;
    let failedCount = 0;
    let firstSong: ApiSong | undefined;

    for (const songId of collection.songIds) {
      const apiSong = songsById.get(songId);
      if (!firstSong && apiSong) firstSong = apiSong;
      const entry = library.songs.get(songId);
      if (!entry) continue;
      if (entry.state === 'ready') {
        readyCount += 1;
        if (entry.bytes !== null) {
          bytes += entry.bytes;
        } else if (apiSong) {
          bytes += estimateSongBytes(apiSong);
        }
      } else if (entry.state === 'waiting') {
        waitingCount += 1;
      } else if (entry.state === 'failed') {
        failedCount += 1;
      }
    }

    const songCount = collection.songIds.length;
    const title =
      kind === 'songs'
        ? 'Downloaded Songs'
        : kind === 'favourites'
          ? collection.title || 'Favourites'
          : collection.title || album?.title || playlist?.name || collection.id;

    const baseSubtitle =
      kind === 'songs'
        ? `${songCount.toLocaleString()} individual ${songCount === 1 ? 'song' : 'songs'}`
        : `${kind === 'album' ? 'Album' : kind === 'playlist' ? 'Playlist' : 'Favourites'} · ${formatSongCount(songCount)}`;

    const detailParts = [
      waitingCount > 0 &&
        `${waitingCount.toLocaleString()} ${library.waitsForWifi ? 'waiting for Wi-Fi' : 'on the way'}`,
      failedCount > 0 && `${failedCount.toLocaleString()} failed`
    ].filter(Boolean);

    const subtitle =
      detailParts.length > 0 ? `${baseSubtitle} · ${detailParts.join(' · ')}` : baseSubtitle;

    return {
      id: collection.id,
      kind,
      title,
      subtitle,
      href: hrefForCollection(collection.id, kind),
      songCount,
      readyCount,
      waitingCount,
      failedCount,
      bytes,
      album,
      playlist,
      coverArtist: album?.artist ?? collection.subtitle ?? firstSong?.albumArtist ?? '',
      coverTitle: album?.title ?? title,
      coverUrl: album?.coverUrl ?? (firstSong ? rowCoverUrlForSong(firstSong) : null)
    };
  });

  return rows.toSorted(
    (a, b) =>
      b.bytes - a.bytes || titleCollator.compare(a.title, b.title) || idCollator.compare(a.id, b.id)
  );
}

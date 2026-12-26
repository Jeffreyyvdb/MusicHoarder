import type { LibraryCollectionItem, LibraryPinnedItem } from '#lib/library-feed.ts';

export const likedPin: LibraryPinnedItem = {
  kind: 'pinned-liked',
  id: 'pinned:liked',
  title: 'Liked Songs',
  subtitle: 'Playlist · 12 songs',
  href: '/tracks?f=mh-liked',
  trackCount: 12,
  searchTerms: ['liked', 'songs']
};

export function albumItem(artist: string, title: string): LibraryCollectionItem {
  const artistKey = artist.toLowerCase().replace(/\s+/g, '-');
  const titleKey = title.toLowerCase().replace(/\s+/g, '-');
  const key = `${artistKey}/${titleKey}`;
  return {
    kind: 'album',
    id: `album:${key}`,
    title,
    subtitle: `Album · ${artist}`,
    href: `/library?album=${encodeURIComponent(key)}`,
    isSynced: false,
    hasLocal: true,
    lastPlayedAtMs: 0,
    addedAtMs: 1_700_000_000_000,
    searchTerms: [...title.toLowerCase().split(/\s+/), ...artist.toLowerCase().split(/\s+/)],
    album: {
      key,
      folderKeys: [key],
      nameKey: `${artist.toLowerCase()}::${title.toLowerCase()}`,
      title,
      artist,
      year: 2020,
      trackCount: 12,
      durationSeconds: 2900,
      byteSize: 120_000_000,
      genre: null,
      label: null,
      catalogNumber: null,
      upc: null,
      releaseDate: null,
      musicBrainzReleaseId: null,
      coverSongId: null,
      addedAtUtc: null,
      playCount: 0,
      trackIds: [],
      coverUrl: null,
      songs: []
    }
  };
}

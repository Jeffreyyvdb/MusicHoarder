import { describe, expect, it } from 'vitest';
import type { AlbumSummary, ApiSong, GroupSummary, LibraryPlaylist } from '#lib/api-client.ts';
import {
  libraryFeed,
  libraryFeedItems,
  matchesFilter,
  parseSort,
  parseView,
  pinnedItems,
  readPref,
  sortFeed,
  spotifyLikedSongs,
  toggleFilter,
  writePref,
  type LibraryFeedInput
} from './library-feed';

function song(id: number, over: Partial<ApiSong> = {}): ApiSong {
  return {
    id,
    sourcePath: `/s/${id}.flac`,
    fileName: `${id}.flac`,
    fileSizeBytes: 1,
    originKind: 'Downloaded',
    ...over
  };
}

function album(
  title: string,
  artist: string,
  songs: ApiSong[],
  addedAtUtc: string | null
): AlbumSummary {
  return {
    key: `/lib/${artist}/${title}`,
    folderKeys: [],
    nameKey: `${artist}::${title}`.toLowerCase(),
    title,
    artist,
    year: null,
    trackCount: songs.length,
    durationSeconds: 0,
    byteSize: 0,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: null,
    addedAtUtc,
    playCount: 0,
    trackIds: songs.map((s) => s.id),
    coverUrl: null,
    songs
  };
}

function artist(key: string, albumCount: number): GroupSummary {
  return {
    key,
    label: key,
    albumCount,
    trackCount: 0,
    byteSize: 0,
    durationSeconds: 0,
    coverArtist: key,
    coverTitle: key,
    coverUrl: null
  };
}

function playlist(
  id: number,
  name: string,
  songIds: number[],
  source: LibraryPlaylist['source'] = null
): LibraryPlaylist {
  return {
    id,
    name,
    source,
    songIds,
    addedSongIds: [],
    missingCount: 0,
    exportToLibrary: false,
    createdAtUtc: `2026-0${id}-01T00:00:00Z`,
    updatedAtUtc: `2026-0${id}-02T00:00:00Z`
  };
}

const s1 = song(1, { lastPlayedAtUtc: '2026-11-01T00:00:00Z' });
const s2 = song(2, { originKind: 'Scanned' });
const s3 = song(3, { lastPlayedAtUtc: '2026-12-01T00:00:00Z' });
const s4 = song(4, {
  spotifyLikedAtUtc: '2026-10-01T00:00:00Z',
  likedAtUtc: '2026-10-02T00:00:00Z'
});
const songs = [s1, s2, s3, s4];

function input(over: Partial<LibraryFeedInput> = {}): LibraryFeedInput {
  return {
    playlists: [
      playlist(1, 'Road Trip', [3]),
      playlist(2, 'Gym', [1], {
        id: 9,
        type: 'spotifyPlaylist',
        name: 'Gym',
        autoSync: true
      })
    ],
    albums: [
      album('Bravo', 'Alpha Band', [s1, s2], '2026-06-01T00:00:00Z'),
      album('Zulu', 'Beta Band', [s4], '2026-09-01T00:00:00Z')
    ],
    artists: [artist('Alpha Band', 1), artist('Beta Band', 1)],
    songsById: new Map(songs.map((s) => [s.id, s])),
    lastPlayedOf: (s) => s.lastPlayedAtUtc,
    ...over
  };
}

const keys = (items: { key: string }[]) => items.map((i) => i.key);

describe('libraryFeedItems', () => {
  it('interleaves playlists, albums and artists with Spotify-shaped subtitles', () => {
    const items = libraryFeedItems(input());
    expect(items.map((i) => [i.kind, i.title, i.subtitle, i.href])).toEqual([
      ['playlist', 'Road Trip', 'Playlist · You', '/playlists/1'],
      ['playlist', 'Gym', 'Playlist · Spotify', '/playlists/2'],
      ['album', 'Bravo', 'Album · Alpha Band', '/library?album=%2Flib%2FAlpha%20Band%2FBravo'],
      ['album', 'Zulu', 'Album · Beta Band', '/library?album=%2Flib%2FBeta%20Band%2FZulu'],
      ['artist', 'Alpha Band', 'Artist · 1 album', '/library?artist=Alpha%20Band'],
      ['artist', 'Beta Band', 'Artist · 1 album', '/library?artist=Beta%20Band']
    ]);
  });

  it('marks what holds scanned files as local and what follows a remote list as synced', () => {
    const items = libraryFeedItems(input());
    expect(items.filter((i) => i.local).map((i) => i.title)).toEqual(['Bravo', 'Alpha Band']);
    expect(items.filter((i) => i.synced).map((i) => i.title)).toEqual(['Gym']);
  });

  it('lists the Spotify Liked Songs as a synced collection only when handed some', () => {
    expect(libraryFeedItems(input()).some((i) => i.kind === 'collection')).toBe(false);
    const items = libraryFeedItems(input({ spotifyLiked: [s4] }));
    const liked = items.find((i) => i.kind === 'collection');
    expect(liked).toMatchObject({
      title: 'Spotify Liked',
      subtitle: 'Synced · 1 song',
      href: '/tracks?f=spotify-liked',
      synced: true
    });
    expect(matchesFilter(liked!, 'playlists')).toBe(true);
  });

  it('dates an artist by its albums', () => {
    const alpha = libraryFeedItems(input()).find((i) => i.key === 'artist:Alpha Band');
    expect(alpha?.playedAt).toBe(Date.parse('2026-11-01T00:00:00Z'));
    expect(alpha?.addedAt).toBe(Date.parse('2026-06-01T00:00:00Z'));
  });

  it('reads plays through the store, so a play counted since the fetch moves an item up', () => {
    const items = libraryFeedItems(
      input({ lastPlayedOf: (s) => (s.id === 4 ? '2026-12-09T00:00:00Z' : s.lastPlayedAtUtc) })
    );
    // The album and its artist both move up; the artist wins the tie on its title.
    expect(
      sortFeed(items, 'recents')
        .slice(0, 2)
        .map((i) => i.title)
    ).toEqual(['Beta Band', 'Zulu']);
  });
});

describe('libraryFeed', () => {
  const items = libraryFeedItems(input());

  it('orders Recents by last play, then by arrival for what was never played', () => {
    expect(keys(libraryFeed(items, { filter: null, sort: 'recents' }))).toEqual([
      'playlist:1', // a track played 2026-12-01
      // 2026-11-01 for all three: then arrival (Gym was made in February), then the title.
      'artist:Alpha Band',
      'album:/lib/Alpha Band/Bravo',
      'playlist:2',
      'artist:Beta Band', // never played: the newest arrival first
      'album:/lib/Beta Band/Zulu'
    ]);
  });

  it('orders Recently added by arrival and Alphabetical by title', () => {
    expect(libraryFeed(items, { filter: null, sort: 'added' }).map((i) => i.title)).toEqual([
      'Beta Band',
      'Zulu',
      'Alpha Band',
      'Bravo',
      'Gym',
      'Road Trip'
    ]);
    expect(libraryFeed(items, { filter: null, sort: 'alpha' }).map((i) => i.title)).toEqual([
      'Alpha Band',
      'Beta Band',
      'Bravo',
      'Gym',
      'Road Trip',
      'Zulu'
    ]);
  });

  it('narrows by each pill', () => {
    const titles = (filter: Parameters<typeof libraryFeed>[1]['filter']) =>
      libraryFeed(items, { filter, sort: 'alpha' }).map((i) => i.title);
    expect(titles('playlists')).toEqual(['Gym', 'Road Trip']);
    expect(titles('albums')).toEqual(['Bravo', 'Zulu']);
    expect(titles('artists')).toEqual(['Alpha Band', 'Beta Band']);
    expect(titles('local')).toEqual(['Alpha Band', 'Bravo']);
    expect(titles('synced')).toEqual(['Gym']);
  });

  it('searches titles and subtitles, ignoring case and accents', () => {
    const found = (query: string) =>
      libraryFeed(items, { filter: null, query, sort: 'alpha' }).map((i) => i.title);
    expect(found('  ROAD ')).toEqual(['Road Trip']);
    expect(found('beta')).toEqual(['Beta Band', 'Zulu']);
    expect(found('zúlu')).toEqual(['Zulu']);
    expect(found('')).toHaveLength(items.length);
  });
});

describe('toggleFilter', () => {
  it('selects a pill, and clears it when the active one is tapped again', () => {
    expect(toggleFilter(null, 'albums')).toBe('albums');
    expect(toggleFilter('albums', 'artists')).toBe('artists');
    expect(toggleFilter('albums', 'albums')).toBeNull();
  });
});

describe('pinnedItems', () => {
  const review = song(5, { originKind: 'Scanned', enrichmentStatus: 'NeedsReview' });
  const base = [...songs, review];

  it('pins Liked Songs for everyone, counting the hearts in My tracks', () => {
    expect(pinnedItems({ trackListSongs: base, admin: false })).toMatchObject([
      { id: 'liked', title: 'Liked Songs', href: '/tracks?f=mh-liked', count: 1, reviewCount: 0 }
    ]);
  });

  it("pins an admin's Local Files, scanned files only, with the ones needing review", () => {
    expect(pinnedItems({ trackListSongs: base, admin: true })[1]).toMatchObject({
      id: 'local',
      title: 'Local Files',
      href: '/tracks?f=local',
      count: 2,
      reviewCount: 1
    });
  });

  it('leaves Local Files out until a scan has found any', () => {
    expect(pinnedItems({ trackListSongs: [s1, s3], admin: true }).map((p) => p.id)).toEqual([
      'liked'
    ]);
  });
});

describe('spotifyLikedSongs', () => {
  it("is the admin's Spotify Liked Songs and nobody else's", () => {
    expect(spotifyLikedSongs(songs, true)).toEqual([s4]);
    expect(spotifyLikedSongs(songs, false)).toEqual([]);
  });
});

describe('preferences', () => {
  it('falls back to the defaults for anything it did not write', () => {
    expect(parseView('grid')).toBe('grid');
    expect(parseView('tiles')).toBe('list');
    expect(parseView(null)).toBe('list');
    expect(parseSort('alpha')).toBe('alpha');
    expect(parseSort('newest')).toBe('recents');
  });

  it('survives storage that is missing or throws', () => {
    const throwing = {
      getItem: () => {
        throw new Error('denied');
      },
      setItem: () => {
        throw new Error('denied');
      }
    } as unknown as Storage;
    expect(readPref('view', throwing)).toBeNull();
    expect(readPref('view', undefined)).toBeNull();
    expect(() => writePref('view', 'grid', throwing)).not.toThrow();
  });

  it('round-trips through working storage', () => {
    const map = new Map<string, string>();
    const storage = {
      getItem: (k: string) => map.get(k) ?? null,
      setItem: (k: string, v: string) => void map.set(k, v)
    } as unknown as Storage;
    writePref('sort', 'added', storage);
    expect(parseSort(readPref('sort', storage))).toBe('added');
  });
});

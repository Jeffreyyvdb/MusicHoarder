import { describe, expect, it } from 'vitest';
import {
  hydrateAlbums,
  sortAlbums,
  type AlbumSummary,
  type AlbumSummaryDto,
  type ApiSong
} from './api-client';

/*
 * What is left of album grouping on this side.
 *
 * The grouping itself — folder keys, the name merge, the year election, the added-date rule — moved
 * to `GET /api/albums`, and is pinned by `AlbumProjectionTests` in the API suite. It used to live
 * here in full AND in a second full copy in the Android client, which is how one added-date rule
 * came to need fixing twice. What stays here is what depends on client state: the per-song stamps
 * the track lists sort on, the grid's own ordering, and the join that turns server cards back into
 * the song rows this app holds.
 */

// Minimal ApiSong factory — only the fields these helpers read.
function song(over: Partial<ApiSong>): ApiSong {
  return {
    id: 0,
    fileName: 'track.flac',
    artist: 'Kanye West',
    albumArtist: 'Kanye West',
    album: 'My Beautiful Dark Twisted Fantasy',
    ...over
  } as ApiSong;
}

/** Minimal album card as the API sends it. */
function card(over: Partial<AlbumSummaryDto> = {}): AlbumSummaryDto {
  const artist = over.artist ?? 'Kanye West';
  const title = over.title ?? 'MBDTF';
  return {
    key: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    folderKeys: [],
    nameKey: `${artist.toLowerCase()}::${title.toLowerCase()}`,
    title,
    artist,
    year: null,
    trackCount: 0,
    durationSeconds: 0,
    byteSize: 0,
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
    ...over
  };
}

describe('sortAlbums', () => {
  // Cards as the API sends them — the grid orders what it is given, it no longer builds it.
  const albums = hydrated([
    card({
      artist: 'Aphex Twin',
      title: 'Hot Rats',
      year: 1969,
      playCount: 1,
      addedAtUtc: '2020-01-01T00:00:00Z'
    }),
    card({
      artist: 'Zappa',
      title: 'Drukqs',
      year: 2001,
      playCount: 10,
      addedAtUtc: '2026-01-01T00:00:00Z'
    })
  ]);
  const titles = (key: Parameters<typeof sortAlbums>[1]) =>
    sortAlbums(albums, key).map((a) => a.title);

  it('orders by each key', () => {
    expect(titles('recent')).toEqual(['Drukqs', 'Hot Rats']);
    expect(titles('artist')).toEqual(['Hot Rats', 'Drukqs']);
    expect(titles('title')).toEqual(['Drukqs', 'Hot Rats']);
    expect(titles('year')).toEqual(['Drukqs', 'Hot Rats']);
    expect(titles('played')).toEqual(['Drukqs', 'Hot Rats']);
  });

  it('breaks ties alphabetically instead of leaving the order it was handed', () => {
    const tied = hydrated([
      card({ artist: 'B', title: 'B album' }),
      card({ artist: 'A', title: 'A album' })
    ]);

    // No play counts, no added dates — every comparator ties, so artist order decides.
    expect(sortAlbums(tied, 'played').map((a) => a.artist)).toEqual(['A', 'B']);
    expect(sortAlbums(tied, 'recent').map((a) => a.artist)).toEqual(['A', 'B']);
  });
});

describe('hydrateAlbums', () => {
  it('resolves track ids to the very song objects the store holds', () => {
    // Identity, not equality: the store mutates a row in place on a heart tap, and the album views
    // only see that because they hold the same object. A copy here would break every overlay.
    const one = song({ id: 1, title: 'Gorgeous' });
    const two = song({ id: 2, title: 'Power' });
    const byId = new Map([one, two].map((s) => [s.id, s]));

    const album = hydrateAlbums([card({ trackIds: [2, 1] })], byId)[0];

    expect(album.songs).toHaveLength(2);
    expect(album.songs[0]).toBe(two);
    expect(album.songs[1]).toBe(one);
  });

  it('drops a track the songs list does not have rather than emitting a hole', () => {
    // The two fetches can straddle a library change; the next refresh reconciles.
    const byId = new Map([[1, song({ id: 1 })]]);

    expect(hydrateAlbums([card({ trackIds: [1, 99] })], byId)[0].songs.map((s) => s.id)).toEqual([
      1
    ]);
  });
});

function hydrated(cards: AlbumSummaryDto[]): AlbumSummary[] {
  return hydrateAlbums(cards, new Map());
}

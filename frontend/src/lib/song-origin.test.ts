import { describe, expect, it } from 'vitest';
import { isSpotifyLiked, spotifyAddedTime, type ApiSong } from './api-client';

function song(over: Partial<ApiSong>): ApiSong {
  return { id: 1, fileName: 'track.flac', ...over } as ApiSong;
}

describe('spotifyAddedTime', () => {
  it("reads Spotify's save date, not the local like", () => {
    const s = song({
      spotifyAddedAtUtc: '2024-03-04T00:00:00Z',
      likedAtUtc: '2026-01-01T00:00:00Z'
    });
    expect(spotifyAddedTime(s)).toBe(Date.parse('2024-03-04T00:00:00Z'));
  });

  it('is 0 when unknown, so those rows sort last under a descending sort', () => {
    expect(spotifyAddedTime(song({}))).toBe(0);
    expect(spotifyAddedTime(song({ spotifyAddedAtUtc: 'not-a-date' }))).toBe(0);
  });

  // For a track that is both saved and in a collected playlist, the save is the meaningful moment —
  // otherwise the Spotify Liked list orders by when a playlist happened to pick the track up.
  it('prefers the Liked Songs date over a playlist add', () => {
    const s = song({
      spotifyAddedAtUtc: '2020-01-01T00:00:00Z',
      spotifyLikedAtUtc: '2025-06-06T00:00:00Z'
    });
    expect(spotifyAddedTime(s)).toBe(Date.parse('2025-06-06T00:00:00Z'));
  });
});

describe('isSpotifyLiked', () => {
  it('reads the Liked Songs date, not the wishlist origin', () => {
    // The point of the separate field: a track already in the library when you liked it has no
    // download behind it, so its originSource says nothing — but the match sweep still dated it.
    expect(
      isSpotifyLiked(song({ originKind: 'Scanned', spotifyLikedAtUtc: '2025-02-02T00:00:00Z' }))
    ).toBe(true);
  });

  // The regression this field exists to prevent. A collected playlist stamps spotifyAddedAtUtc with
  // the date the track entered *that playlist*, which is not a save — filtering on it would drag in
  // every playlist track you never liked.
  it('does not claim a playlist track you never saved', () => {
    expect(
      isSpotifyLiked(
        song({ originSource: 'SpotifyPlaylist', spotifyAddedAtUtc: '2025-02-02T00:00:00Z' })
      )
    ).toBe(false);
  });
});

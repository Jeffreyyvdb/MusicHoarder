import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import type { ApiSong, SongOriginSource } from './api-client.ts';
import { isTrackListSong } from './track-list-view.svelte.ts';

const origins: SongOriginSource[] = [
  'None',
  'SpotifyLiked',
  'SpotifyPlaylist',
  'DeezerPlaylist',
  'YouTubePlaylist',
  'AlbumCompletion',
  'ArtistRequest',
  'FollowedArtist',
  'DirectUrl'
];

// Album completion added it: said by the server's flag, by the stored intent, or by both.
const albumFillMark = fc.constantFrom<Partial<ApiSong>>(
  { isAlbumFill: true },
  { acquisitionIntent: 'AlbumFill' },
  { isAlbumFill: true, acquisitionIntent: 'AlbumFill' }
);

const like = fc.constantFrom<Partial<ApiSong>>(
  {},
  { likedAtUtc: '2026-01-01T00:00:00Z' },
  { spotifyLikedAtUtc: '2025-06-01T00:00:00Z' }
);

describe('Tracks list scope (#453)', () => {
  it('an album-fill track is in the Tracks list exactly when it is liked, wherever it came from', async () => {
    await fc.assert(
      fc.property(fc.constantFrom(...origins), albumFillMark, like, (originSource, fill, liked) => {
        const song = {
          id: 1,
          fileName: 'track-1.opus',
          title: 'Track',
          artist: 'Artist',
          album: 'Album',
          isBuilt: true,
          originKind: 'Downloaded',
          originSource,
          ...fill,
          ...liked
        } as ApiSong;

        expect(isTrackListSong(song)).toBe(Object.keys(liked).length > 0);
      })
    );
  });
});

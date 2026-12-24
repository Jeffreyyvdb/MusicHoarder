import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { buildDisplayRows } from './album-rows.ts';
import type { AlbumTracklist, ApiSong, CanonicalTrack } from './api-client.ts';

// Small id and number ranges, so repeated song ids, two canonical tracks claiming one song, and
// two tracks sharing a disc and track number (a merged compilation tracklist) all come up often.
const songId = fc.integer({ min: 1, max: 6 });

const ownedSongs = fc
  .array(
    fc.record({
      id: songId,
      trackNumber: fc.option(fc.integer({ min: 1, max: 4 }), { nil: undefined })
    }),
    { maxLength: 8 }
  )
  .map((rows) => rows.map((r) => ({ ...r, fileName: 'track.flac' }) as ApiSong));

const canonicalTrack: fc.Arbitrary<CanonicalTrack> = fc.record({
  discNumber: fc.integer({ min: 1, max: 2 }),
  trackNumber: fc.integer({ min: 1, max: 4 }),
  title: fc.constantFrom('A', 'B', null),
  durationMs: fc.constantFrom(180_000, null),
  musicBrainzRecordingId: fc.constant(null),
  corroboratingProviders: fc.constant([]),
  corroborationCount: fc.constant(0),
  isContested: fc.boolean(),
  ownedSongId: fc.option(songId, { nil: null })
});

const tracklist: fc.Arbitrary<AlbumTracklist | null> = fc.option(
  fc.array(canonicalTrack, { maxLength: 8 }).map((tracks) => ({
    artist: 'Verschiedene Interpreten',
    album: 'New Wave',
    year: null,
    coverArtUrl: null,
    resolvedTrackCount: tracks.length,
    trackCountContested: false,
    ownedCount: 0,
    totalCount: tracks.length,
    sources: [],
    tracks
  })),
  { nil: null }
);

describe('album display rows (#335)', () => {
  it('no two rows share a key, whatever the songs and tracklist', async () => {
    await fc.assert(
      fc.property(ownedSongs, tracklist, (songs, tl) => {
        const keys = buildDisplayRows(songs, tl).map((r) => r.key);
        expect(new Set(keys).size).toBe(keys.length);
      })
    );
  });

  it('every owned song shows exactly once, and every canonical track keeps its slot', async () => {
    await fc.assert(
      fc.property(ownedSongs, tracklist, (songs, tl) => {
        const rows = buildDisplayRows(songs, tl);
        const ownedIds = rows.flatMap((r) => (r.kind === 'owned' ? [r.song.id] : []));
        expect(ownedIds.toSorted((a, b) => a - b)).toEqual(
          [...new Set(songs.map((s) => s.id))].toSorted((a, b) => a - b)
        );
        if (tl) {
          expect(rows.slice(0, tl.tracks.length).map((r) => [r.disc, r.n])).toEqual(
            tl.tracks.map((t) => [t.discNumber, t.trackNumber])
          );
        }
      })
    );
  });
});

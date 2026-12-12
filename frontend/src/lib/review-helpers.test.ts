import { describe, expect, it } from 'vitest';
import type { ApiSong, EnrichmentDetail, ReviewQueueSong } from './api-client';
import { beforeAfterRows, buildTimeline, reasonFor, confidencePercent } from './review-helpers';

describe('reasonFor', () => {
  it('returns no_fingerprint when the fingerprint is missing', () => {
    expect(reasonFor({ hasFingerprint: false, matchWarnings: [], matchConfidence: 0.5 }).key).toBe(
      'no_fingerprint'
    );
    expect(
      reasonFor({ hasFingerprint: undefined, matchWarnings: [], matchConfidence: 0.5 }).key
    ).toBe('no_fingerprint');
  });

  it('returns multiple_matches when more than one warning is present', () => {
    const r = reasonFor({ hasFingerprint: true, matchWarnings: ['a', 'b'], matchConfidence: 0.5 });
    expect(r.key).toBe('multiple_matches');
  });

  it('returns low_confidence when confidence is below 0.7', () => {
    const r = reasonFor({ hasFingerprint: true, matchWarnings: [], matchConfidence: 0.42 });
    expect(r.key).toBe('low_confidence');
  });

  it('returns below_threshold (not low_confidence) when confidence is >= 0.7', () => {
    // The regression this plan fixes: the old unconditional fallback labelled every
    // mid-confidence row "Low confidence". A >= 0.7 row is now a distinct reason.
    const r = reasonFor({ hasFingerprint: true, matchWarnings: [], matchConfidence: 0.82 });
    expect(r.key).toBe('below_threshold');
    expect(r.label).toBe('Needs review');
  });

  it('returns below_threshold when confidence is unknown but a fingerprint exists', () => {
    const r = reasonFor({ hasFingerprint: true, matchWarnings: [], matchConfidence: null });
    expect(r.key).toBe('below_threshold');
  });
});

describe('confidencePercent', () => {
  it('rounds to a whole-percent string', () => {
    expect(confidencePercent({ matchConfidence: 0.825 })).toBe('83%');
    expect(confidencePercent({ matchConfidence: 0.9 })).toBe('90%');
  });

  it('returns null when confidence is unknown', () => {
    expect(confidencePercent({ matchConfidence: null })).toBeNull();
    expect(confidencePercent({ matchConfidence: undefined })).toBeNull();
  });
});

describe('buildTimeline', () => {
  it('emits plain-language descriptions and sentence-case stage labels', () => {
    const track = {
      fileName: 'track02.flac',
      hasFingerprint: true
    } as ApiSong;
    const detail = {
      indexedAtUtc: '2026-10-01T14:22:01.120Z',
      libraryBuiltAtUtc: '2026-10-01T14:22:02.920Z',
      enrichmentStatus: 'Complete',
      source: { title: null, artist: null },
      providerAttempts: [
        {
          provider: 'AcoustID',
          status: 'Matched',
          attemptedAtUtc: '2026-10-01T14:22:02.110Z',
          candidate: { title: 'Midnight City', matchedBy: 'AcoustID', matchConfidence: 0.98 }
        },
        {
          provider: 'MusicBrainz',
          status: 'Matched',
          attemptedAtUtc: '2026-10-01T14:22:02.500Z',
          candidate: { title: 'Midnight City', matchedBy: 'MusicBrainz', matchConfidence: 0.95 }
        }
      ]
    } as unknown as EnrichmentDetail;

    const events = buildTimeline(track, detail);

    expect(events.map((e) => ({ key: e.key, stage: e.stage, description: e.description }))).toEqual(
      [
        {
          key: 'scan',
          stage: 'Scan',
          description: 'Discovered track02.flac · No embedded track tags'
        },
        {
          key: 'fp',
          stage: 'Fingerprint',
          description: 'Audio fingerprint created'
        },
        {
          key: 'attempt:AcoustID:2026-10-01T14:22:02.110Z',
          stage: 'Fingerprint lookup',
          description: 'AcoustID matched · Midnight City'
        },
        {
          key: 'attempt:MusicBrainz:2026-10-01T14:22:02.500Z',
          stage: 'Metadata',
          description: 'MusicBrainz matched · Midnight City'
        },
        {
          key: 'write',
          stage: 'Written',
          description: 'Saved to library'
        }
      ]
    );

    for (const ev of events) {
      expect(ev.stage).not.toBe('FP LOOKUP');
      expect(ev.description).not.toMatch(/ID3|Chromaprint/i);
    }
  });
});

describe('beforeAfterRows', () => {
  it('populates embedded values from fallback ReviewQueueSong original* and queue fields when detail is absent', () => {
    const track = {
      id: 10,
      title: 'Enriched Title',
      artist: 'Enriched Artist',
      album: 'Enriched Album',
      albumArtist: 'Queue Album Artist',
      year: 2021,
      trackNumber: 4,
      originalTitle: 'Original Embedded Title',
      originalArtist: 'Original Embedded Artist',
      originalAlbum: 'Original Embedded Album'
    } as ReviewQueueSong;

    const rows = beforeAfterRows(null, track);
    const byKey = Object.fromEntries(rows.map((r) => [r.key, r.embedded]));

    expect(byKey).toEqual({
      title: 'Original Embedded Title',
      artist: 'Original Embedded Artist',
      albumArtist: 'Queue Album Artist',
      album: 'Original Embedded Album',
      year: '2021',
      trackNumber: '4'
    });
    for (const r of rows) {
      expect(r.sourceLabel).toBeNull();
    }
  });

  it('falls back to current queue-row title/artist/album when original* fields are absent', () => {
    const track = {
      id: 11,
      title: 'File Title',
      artist: 'File Artist',
      album: 'File Album',
      albumArtist: null,
      year: null,
      trackNumber: null
    } as unknown as ReviewQueueSong;

    const rows = beforeAfterRows(undefined, track);
    const byKey = Object.fromEntries(rows.map((r) => [r.key, r.embedded]));

    expect(byKey).toEqual({
      title: 'File Title',
      artist: 'File Artist',
      albumArtist: '',
      album: 'File Album',
      year: '',
      trackNumber: ''
    });
  });

  it('prefers detail.source over fallback track fields when detail.source is present', () => {
    const track = {
      id: 12,
      title: 'Fallback Title',
      artist: 'Fallback Artist',
      album: 'Fallback Album',
      albumArtist: 'Fallback Album Artist',
      year: 2020,
      trackNumber: 2,
      originalTitle: 'Queue Original Title'
    } as ReviewQueueSong;

    const detail = {
      source: {
        title: 'Authoritative Source Title',
        artist: 'Authoritative Source Artist',
        album: 'Authoritative Source Album',
        albumArtist: 'Authoritative Source AA',
        year: 1998,
        trackNumber: 9
      },
      changeLog: []
    } as unknown as EnrichmentDetail;

    const rows = beforeAfterRows(detail, track);
    const byKey = Object.fromEntries(rows.map((r) => [r.key, r.embedded]));

    expect(byKey).toEqual({
      title: 'Authoritative Source Title',
      artist: 'Authoritative Source Artist',
      albumArtist: 'Authoritative Source AA',
      album: 'Authoritative Source Album',
      year: '1998',
      trackNumber: '9'
    });
  });
});

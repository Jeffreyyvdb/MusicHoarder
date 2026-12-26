import { describe, expect, it } from 'vitest';
import type { ListeningRecentStream } from '#lib/api-client.ts';
import {
  activityBuckets,
  activityBucketUnit,
  buildPlayableQueue,
  clockArcs,
  formatHours,
  groupRecentByDay,
  parseListeningRange,
  skippedTrackLine,
  skipsLabel
} from './listening';

const stream = (songId: number, playedAtUtc: string): ListeningRecentStream => ({
  songId,
  title: `Song ${songId}`,
  playedAtUtc
});

describe('parseListeningRange', () => {
  it('keeps a known range and falls back to 4 weeks for anything else', () => {
    expect(parseListeningRange('1y')).toBe('1y');
    expect(parseListeningRange('all')).toBe('all');
    expect(parseListeningRange('forever')).toBe('4w');
    expect(parseListeningRange(null)).toBe('4w');
  });
});

describe('groupRecentByDay', () => {
  const now = Date.parse('2026-11-17T12:00:00Z');

  it('puts one header over each local day, newest first', () => {
    const groups = groupRecentByDay(
      [
        stream(1, '2026-11-17T09:00:00Z'),
        stream(2, '2026-11-17T01:00:00Z'),
        stream(3, '2026-11-16T22:00:00Z'),
        stream(4, '2026-11-10T22:00:00Z')
      ],
      0,
      now
    );
    expect(groups.map((g) => [g.label, g.items.length])).toEqual([
      ['Today', 2],
      ['Yesterday', 1],
      [expect.stringContaining('10'), 1]
    ]);
  });

  it('groups by the caller’s local day, not the UTC one', () => {
    const groups = groupRecentByDay(
      [stream(1, '2026-11-17T12:00:00Z'), stream(2, '2026-11-16T22:30:00Z')],
      120,
      now
    );
    expect(groups.map((g) => g.label)).toEqual(['Today']);
    expect(groups[0].key).toBe('2026-11-17');
  });

  it('preserves each stream’s original flat index across day groups', () => {
    const groups = groupRecentByDay(
      [
        stream(10, '2026-11-17T10:00:00Z'),
        stream(20, '2026-11-17T08:00:00Z'),
        stream(10, '2026-11-16T21:00:00Z'),
        stream(30, '2026-11-10T15:00:00Z')
      ],
      0,
      now
    );
    expect(groups.map((g) => g.items.map((item) => [item.songId, item.index]))).toEqual([
      [
        [10, 0],
        [20, 1]
      ],
      [[10, 2]],
      [[30, 3]]
    ]);
  });

  it('keeps original flat indices when an entry with an invalid timestamp is skipped', () => {
    const groups = groupRecentByDay(
      [
        stream(10, '2026-11-17T10:00:00Z'),
        stream(99, 'not-a-date'),
        stream(10, '2026-11-16T21:00:00Z')
      ],
      0,
      now
    );
    expect(groups.map((g) => g.items.map((item) => [item.songId, item.index]))).toEqual([
      [[10, 0]],
      [[10, 2]]
    ]);
  });
});

describe('buildPlayableQueue', () => {
  const lookup = new Map([
    [10, { id: 10, title: 'Midnight Drive' }],
    [20, { id: 20, title: 'Sunset Boulevard' }],
    [30, { id: 30, title: 'Nightcall' }]
  ]);

  it('preserves the exact startIndex when selecting a later occurrence of a repeated song', () => {
    const queue = buildPlayableQueue([10, 20, 10, 30], 2, lookup);
    expect(queue).toEqual({
      items: [lookup.get(10), lookup.get(20), lookup.get(10), lookup.get(30)],
      startIndex: 2
    });
  });

  it('adjusts startIndex accurately when removed tracks appear before the clicked entry', () => {
    const queue = buildPlayableQueue([999, 10, 888, 20, 777, 10, 30], 5, lookup);
    expect(queue).toEqual({
      items: [lookup.get(10), lookup.get(20), lookup.get(10), lookup.get(30)],
      startIndex: 2
    });
  });

  it('returns null when the clicked entry is not in the library or out of bounds', () => {
    expect(buildPlayableQueue([10, 999, 20], 1, lookup)).toBeNull();
    expect(buildPlayableQueue([10, 20], -1, lookup)).toBeNull();
    expect(buildPlayableQueue([10, 20], 2, lookup)).toBeNull();
    expect(buildPlayableQueue([], 0, lookup)).toBeNull();
  });
});

describe('activityBuckets', () => {
  it('gives 4 weeks a bar per day, empty days kept', () => {
    const buckets = activityBuckets(
      [{ date: '2026-11-17', streams: 3, minutes: 9 }],
      '4w',
      '2026-11-17'
    );
    expect(buckets).toHaveLength(28);
    expect(buckets.at(-1)).toMatchObject({ key: '2026-11-17', streams: 3 });
    expect(buckets[0].key).toBe('2026-10-21');
  });

  it('sums 6 months by Monday-first week', () => {
    const buckets = activityBuckets(
      [
        { date: '2026-11-16', streams: 2, minutes: 1 },
        { date: '2026-11-17', streams: 3, minutes: 1 }
      ],
      '6m',
      '2026-11-17'
    );
    expect(buckets).toHaveLength(26);
    expect(buckets.at(-1)).toMatchObject({ key: '2026-11-16', streams: 5 });
  });

  it('gives a year twelve months ending this one', () => {
    const buckets = activityBuckets(
      [{ date: '2026-03-02', streams: 4, minutes: 1 }],
      '1y',
      '2026-11-17'
    );
    expect(buckets).toHaveLength(12);
    expect(buckets.at(-1)?.key).toBe('2026-11');
    expect(buckets.find((b) => b.key === '2026-03')?.streams).toBe(4);
    expect(buckets[0].key).toBe('2025-12');
  });

  it('switches lifetime to years once it spans more than three', () => {
    const buckets = activityBuckets(
      [
        { date: '2021-05-01', streams: 1, minutes: 1 },
        { date: '2026-01-01', streams: 2, minutes: 1 }
      ],
      'all',
      '2026-11-17'
    );
    expect(buckets.map((b) => b.key)).toEqual(['2021', '2022', '2023', '2024', '2025', '2026']);
    expect(buckets[0].streams).toBe(1);
  });
});

describe('activityBucketUnit', () => {
  it('matches the bucket granularity of the loaded range', () => {
    expect(activityBucketUnit('4w', '2026-03-01')).toBe('day');
    expect(activityBucketUnit('6m', '2026-03-02')).toBe('week');
    expect(activityBucketUnit('1y', '2026-03')).toBe('month');
    expect(activityBucketUnit('all', '2026-03')).toBe('month');
    expect(activityBucketUnit('all', '2026')).toBe('year');
  });
});

describe('clockArcs', () => {
  it('makes 24 arcs and scales level and outer radius monotonically to the busiest hour', () => {
    const clock = Array.from({ length: 24 }, (_, h) =>
      h === 5 ? 100 : h === 6 ? 50 : h === 7 ? 1 : 0
    );
    const arcs = clockArcs(clock, 100, 100, 52, 92);
    expect(arcs).toHaveLength(24);
    expect(arcs[5].level).toBe(1);
    expect(arcs[6].level).toBe(0.5);
    expect(arcs[7].level).toBe(0.01);
    expect(arcs[0].level).toBe(0);

    // Zero-stream baseline stays visible above inner, with a distinct step up to the smallest non-zero hour.
    expect(arcs[0].outerRadius).toBeGreaterThan(52);
    expect(arcs[7].outerRadius).toBeGreaterThan(arcs[0].outerRadius + 4);
    expect(arcs[6].outerRadius).toBeGreaterThan(arcs[7].outerRadius);
    expect(arcs[5].outerRadius).toBe(92);

    // Path arc commands reflect the scaled outer radius for each segment.
    expect(arcs[0].path).toContain(
      `A ${arcs[0].outerRadius.toFixed(2)} ${arcs[0].outerRadius.toFixed(2)} 0 0 1`
    );
    expect(arcs[5].path).toContain('A 92.00 92.00 0 0 1');
  });

  it('renders 24 visible baseline arcs without NaN for an empty clock', () => {
    const arcs = clockArcs(new Array(24).fill(0), 100, 100, 52, 92);
    expect(arcs).toHaveLength(24);
    expect(arcs.every((a) => a.level === 0)).toBe(true);
    expect(arcs.every((a) => a.outerRadius > 52 && a.outerRadius < 92)).toBe(true);
    expect(arcs.every((a) => !a.path.includes('NaN'))).toBe(true);
  });
});

describe('formatHours', () => {
  it('keeps a decimal under ten hours', () => {
    expect(formatHours(90)).toBe('1.5');
    expect(formatHours(60 * 25)).toBe('25');
  });
});

describe('skipsLabel', () => {
  it('counts skips beside plays, each in its own number', () => {
    expect(skipsLabel(5, 9)).toBe('5 skips · 9 plays');
    expect(skipsLabel(1, 1)).toBe('1 skip · 1 play');
  });
});

describe('skippedTrackLine', () => {
  it('says where in the song Next is usually pressed', () => {
    expect(
      skippedTrackLine({ artist: 'Artist', album: 'Album', medianPositionSeconds: 83.4 })
    ).toBe('Artist · usually at 1:23');
    expect(skippedTrackLine({ artist: 'Artist', medianPositionSeconds: 0 })).toBe(
      'Artist · usually at 0:00'
    );
  });

  it('falls back to the album when no skip carried a position', () => {
    expect(
      skippedTrackLine({ artist: 'Artist', album: 'Album', medianPositionSeconds: null })
    ).toBe('Artist · Album');
    expect(skippedTrackLine({ album: 'Album' })).toBe('Album');
    expect(skippedTrackLine({})).toBe('');
  });
});

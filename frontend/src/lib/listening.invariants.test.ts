import { describe, expect, it } from 'vitest';
import { groupRecentByDay } from './listening';
import type { ListeningRecentStream } from '#lib/api-client.ts';

/*
 * The Listening page keys `{#each recentGroups as group (group.key)}`, so a repeated day key crashes
 * the page with each_key_duplicate. groupRecentByDay only merges *consecutive* streams of a day; the
 * server (ListeningStatsCalculator: OrderByDescending(PlayedAtUtc)) sends them newest first.
 *
 * Domain: every list of 0-4 instants drawn from 7 instants straddling three UTC midnights and two
 * local midnights, at each of 7 offsets (-720, -300, -1, 0, +1, +345, +840 minutes), nowMs fixed.
 * The function sees only the day key of each instant, so this covers every ordering of up to four
 * key changes, which is every shape a longer list has between two adjacent items.
 */

const INSTANTS = [
  '2026-11-28T23:59:59Z',
  '2026-11-29T00:00:00Z',
  '2026-11-29T05:00:00Z',
  '2026-11-29T18:15:00Z',
  '2026-11-29T23:59:59.999Z',
  '2026-11-30T00:00:00Z',
  '2026-11-30T12:00:00Z'
];
const OFFSETS = [-720, -300, -1, 0, 1, 345, 840];
const NOW = Date.parse('2026-11-30T13:00:00Z');

function* sequencesUpTo<T>(items: readonly T[], maxLength: number): Generator<T[]> {
  yield [];
  let layer: T[][] = [[]];
  for (let n = 1; n <= maxLength; n++) {
    const next: T[][] = [];
    for (const prefix of layer) for (const item of items) next.push([...prefix, item]);
    yield* next;
    layer = next;
  }
}

const stream = (playedAtUtc: string) => ({ songId: 1, playedAtUtc }) as ListeningRecentStream;

describe('groupRecentByDay', () => {
  it('gives distinct day keys and keeps every stream once, for every newest-first list', () => {
    const bad: unknown[] = [];
    for (const list of sequencesUpTo(INSTANTS, 4)) {
      const sorted = list.toSorted((a, b) => Date.parse(b) - Date.parse(a));
      if (sorted.join(',') !== list.join(',')) continue;
      for (const offset of OFFSETS) {
        const groups = groupRecentByDay(list.map(stream), offset, NOW);
        const keys = groups.map((g) => g.key);
        const flat = groups.flatMap((g) => g.items.map((i) => i.playedAtUtc));
        if (new Set(keys).size !== keys.length || flat.join(',') !== list.join(','))
          bad.push({ list, offset, keys });
      }
    }
    expect(bad, 'sorted input => unique group keys, streams preserved in order').toEqual([]);
  });

  it('repeats a day key when the list is not newest first (the server ordering is load-bearing)', () => {
    const groups = groupRecentByDay(
      ['2026-11-30T12:00:00Z', '2026-11-29T05:00:00Z', '2026-11-30T00:00:00Z'].map(stream),
      0,
      NOW
    );
    expect(groups.map((g) => g.key)).toEqual(['2026-11-30', '2026-11-29', '2026-11-30']);
  });
});

import { describe, expect, it } from 'vitest';
import {
  countLabel,
  dayLabel,
  isExpired,
  isRevoked,
  niceMax,
  parseDay,
  peakDay,
  shareDetailId,
  shareListHref,
  shareListView,
  shareTitle,
  sumDaily
} from './share-stats';

const url = (path: string) => new URL(path, 'https://musichoarder.test');

describe('share links URLs', () => {
  it('reads the list view, defaulting to the live links', () => {
    expect(shareListView(url('/shares'))).toBe('active');
    expect(shareListView(url('/shares?view=expired'))).toBe('expired');
    expect(shareListView(url('/shares?view=revoked'))).toBe('revoked');
    expect(shareListView(url('/shares?view=nonsense'))).toBe('active');
  });

  it('reads a pushed link id and ignores anything that is not one', () => {
    expect(shareDetailId(url('/shares?link=12'))).toBe(12);
    expect(shareDetailId(url('/shares'))).toBeNull();
    for (const bad of ['0', '-3', '1.5', 'abc', '']) {
      expect(shareDetailId(url(`/shares?link=${bad}`)), bad).toBeNull();
    }
  });

  it('round-trips a view through its list href', () => {
    for (const view of ['active', 'expired', 'revoked'] as const) {
      expect(shareListView(url(shareListHref(view)))).toBe(view);
    }
    expect(shareListHref('active')).toBe('/shares');
    expect(shareListHref('expired')).toBe('/shares?view=expired');
    expect(shareListHref('revoked')).toBe('/shares?view=revoked');
  });
});

describe('share link lifecycle classification', () => {
  const now = Date.parse('2026-12-26T12:00:00Z');

  it('classifies active, expired, and revoked rows into disjoint buckets', () => {
    const liveNoExpiry = { revokedAtUtc: null, expiresAtUtc: null };
    const liveFutureExpiry = { revokedAtUtc: null, expiresAtUtc: '2026-12-27T00:00:00Z' };
    const expiredExact = { revokedAtUtc: null, expiresAtUtc: '2026-12-26T12:00:00Z' };
    const expiredPast = { revokedAtUtc: null, expiresAtUtc: '2026-12-16T00:00:00Z' };
    const revokedOnly = { revokedAtUtc: '2026-12-20T00:00:00Z', expiresAtUtc: null };
    const revokedAndExpired = {
      revokedAtUtc: '2026-12-20T00:00:00Z',
      expiresAtUtc: '2026-12-16T00:00:00Z'
    };
    const invalidExpiry = { revokedAtUtc: null, expiresAtUtc: 'not-a-date' };

    const rows = [
      liveNoExpiry,
      liveFutureExpiry,
      expiredExact,
      expiredPast,
      revokedOnly,
      revokedAndExpired,
      invalidExpiry
    ];

    const active = rows.filter((r) => !isRevoked(r) && !isExpired(r, now));
    const expired = rows.filter((r) => !isRevoked(r) && isExpired(r, now));
    const revoked = rows.filter(isRevoked);

    expect(active).toEqual([liveNoExpiry, liveFutureExpiry, invalidExpiry]);
    expect(expired).toEqual([expiredExact, expiredPast]);
    expect(revoked).toEqual([revokedOnly, revokedAndExpired]);
  });
});

describe('share link words', () => {
  it('names an album link by its album and a song link by its song', () => {
    expect(shareTitle({ scope: 'Album', title: 'One More Time', album: 'Discovery' })).toBe(
      'Discovery'
    );
    expect(shareTitle({ scope: 'Album', title: 'One More Time', album: '  ' })).toBe(
      'One More Time'
    );
    expect(shareTitle({ scope: 'Song', title: 'One More Time', album: 'Discovery' })).toBe(
      'One More Time'
    );
  });

  it('pluralises counts', () => {
    expect(countLabel(1, 'open', 'opens')).toBe('1 open');
    expect(countLabel(0, 'open', 'opens')).toBe('0 opens');
    expect(countLabel(1204, 'open', 'opens')).toBe(`${(1204).toLocaleString()} opens`);
  });
});

describe('opens chart', () => {
  it('rounds the axis up to 1, 2 or 5 × 10ⁿ', () => {
    expect(niceMax(0)).toBe(1);
    expect(niceMax(1)).toBe(1);
    expect(niceMax(2)).toBe(2);
    expect(niceMax(3)).toBe(5);
    expect(niceMax(6)).toBe(10);
    expect(niceMax(11)).toBe(20);
    expect(niceMax(40)).toBe(50);
    expect(niceMax(501)).toBe(1000);
  });

  it('reads a day as local midnight, not UTC', () => {
    const d = parseDay('2026-09-24');
    expect([d.getFullYear(), d.getMonth(), d.getDate(), d.getHours()]).toEqual([2026, 8, 24, 0]);
  });

  it('names today and yesterday', () => {
    const now = new Date(2026, 8, 24, 15, 0);
    expect(dayLabel('2026-09-24', now)).toBe('Today');
    expect(dayLabel('2026-09-23', now)).toBe('Yesterday');
    expect(dayLabel('2026-09-01', now)).not.toMatch(/Today|Yesterday/);
  });

  it('totals a window and finds its busiest day', () => {
    const daily = [
      { date: '2026-09-22', views: 0, visitors: 0, plays: 0 },
      { date: '2026-09-23', views: 7, visitors: 5, plays: 2 },
      { date: '2026-09-24', views: 3, visitors: 3, plays: 1 }
    ];
    expect(sumDaily(daily)).toEqual({ views: 10, plays: 3 });
    expect(peakDay(daily)?.date).toBe('2026-09-23');
    expect(peakDay(daily.slice(0, 1))).toBeNull();
  });
});

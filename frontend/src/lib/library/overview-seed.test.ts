import { describe, expect, it } from 'vitest';
import { overviewDailySeed } from './overview-seed.ts';

describe('overviewDailySeed', () => {
  it('scopes seeds per account', () => {
    const today = new Date(2026, 10, 25, 13, 0);

    expect(overviewDailySeed('admin-1', today)).not.toBe(overviewDailySeed('member-1', today));
    expect(overviewDailySeed(null, today)).toBe('2026-11-25');
  });
});

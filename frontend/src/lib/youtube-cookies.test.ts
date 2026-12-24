import { describe, expect, it } from 'vitest';
import type { YouTubeCookieCheck } from '#lib/api-client.ts';
import {
  CookieFileError,
  MAX_COOKIE_FILE_BYTES,
  describeExpiry,
  readCookieFile,
  summarizeCheck
} from '#lib/youtube-cookies.ts';

const NOW = Date.parse('2026-11-30T12:00:00Z');

function check(overrides: Partial<YouTubeCookieCheck>): YouTubeCookieCheck {
  return {
    state: 'signedIn',
    checkedAtUtc: '2026-11-30T12:00:00Z',
    accountName: null,
    channelHandle: null,
    email: null,
    error: null,
    ...overrides
  };
}

describe('describeExpiry', () => {
  it('counts the days to a future expiry', () => {
    expect(describeExpiry('2027-01-08T12:00:00Z', NOW)?.relative).toBe('in 39 days');
    expect(describeExpiry('2026-12-01T12:00:00Z', NOW)?.relative).toBe('in 1 day');
  });

  it('says so when the date has passed', () => {
    expect(describeExpiry('2026-11-21T12:00:00Z', NOW)?.relative).toBe('expired 9 days ago');
  });

  it('reads today for the same day', () => {
    expect(describeExpiry('2026-11-30T15:00:00Z', NOW)?.relative).toBe('today');
  });

  it('is empty for a bad date', () => {
    expect(describeExpiry('nonsense', NOW)).toBeNull();
  });
});

describe('summarizeCheck', () => {
  it('flags signed-out cookies as a problem', () => {
    expect(summarizeCheck(check({ state: 'signedOut' })).problem).toBe(true);
  });

  it('shows why a check could not run without calling it a problem', () => {
    expect(summarizeCheck(check({ state: 'unknown', error: 'HTTP 429' }))).toEqual({
      value: 'Couldn’t check',
      sublabel: 'HTTP 429',
      problem: false
    });
  });
});

describe('readCookieFile', () => {
  const file = (name: string, text: string, size = text.length) => ({
    name,
    size,
    text: () => Promise.resolve(text)
  });

  it('refuses a file over the size the server accepts', async () => {
    const big = file('big.txt', 'x', MAX_COOKIE_FILE_BYTES + 1);
    await expect(readCookieFile(big)).rejects.toBeInstanceOf(CookieFileError);
  });

  it('refuses an empty file', async () => {
    await expect(readCookieFile(file('empty.txt', '  \n'))).rejects.toThrow(/empty/);
  });
});

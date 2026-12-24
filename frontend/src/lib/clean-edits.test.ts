import { describe, expect, it } from 'vitest';
import type { CleanEditItem, CleanEditVerdict } from '#lib/api-client.ts';
import {
  automaticReplacementDescription,
  clock,
  evidenceLine,
  notCheckedCount,
  replacementLine,
  shouldShowRetry
} from './clean-edits.ts';

const item = (over: Partial<CleanEditItem>): CleanEditItem => ({
  songId: 1,
  artist: 'Kanye West',
  title: 'Stronger',
  verdict: 'cleanMaster',
  margin: 0.68,
  editedSeconds: 0.26,
  references: [
    { edition: 'clean', id: 'itunes:1442846328', correlation: 0.91 },
    { edition: 'explicit', id: 'deezer:1178682', correlation: 0.94 },
    { edition: 'explicit', id: 'deezer:630827242', correlation: 0.89 }
  ],
  mutedAtSeconds: [],
  checkedAtUtc: '2026-11-27T10:00:00Z',
  ...over
});

describe('clean edits', () => {
  it('says which test flagged a clean master, how decisively, and from which catalogs', () => {
    expect(evidenceLine(item({}))).toBe(
      'Follows the clean edition · 68% closer to it · 0.3 s differ · Deezer and iTunes previews'
    );
  });

  it('lists where words are muted once per second and counts the ones it leaves out', () => {
    const muted = item({
      verdict: 'mutedWords',
      references: [{ edition: 'explicit', id: 'deezer:4232303', correlation: 0.96 }],
      mutedAtSeconds: [53, 53.5, 64.3, 70, 80, 91]
    });

    expect(evidenceLine(muted)).toBe(
      'Muted at 0:53, 1:04, 1:10, 1:20 and 1 more · Deezer previews'
    );
  });

  it('counts the songs that have no check yet', () => {
    const counts = { cleanMaster: 2, explicit: 5, failed: 1 } as Record<CleanEditVerdict, number>;

    expect(notCheckedCount(counts, 20)).toBe(12);
    expect(notCheckedCount(counts, 3)).toBe(0);
  });

  it('writes a clock time', () => {
    expect(clock(0)).toBe('0:00');
    expect(clock(64.3)).toBe('1:04');
    expect(clock(3725)).toBe('62:05');
  });

  it('says what is being done about a found song, with eligibility and keep states', () => {
    const line = (explicitVersion: CleanEditItem['explicitVersion']) =>
      replacementLine(item({ explicitVersion }));

    expect(line(undefined)).toBeNull();
    expect(line({ state: 'waiting' })).toBe('Waiting to look for the explicit version');
    expect(line({ state: 'searching' })).toBe('Looking for the explicit version');
    expect(line({ state: 'replacing' })).toBe('Explicit version found, replacing the file');
    expect(line({ state: 'retrying', detail: 'provider down' })).toBe(
      'Will look again: provider down'
    );
    expect(line({ state: 'ownFile' })).toBe('Your own file, not replaced automatically');
    expect(line({ state: 'noProvider' })).toBe('No download provider configured');
    expect(line({ state: 'needsLosslessProvider', detail: 'FLAC' })).toBe(
      'Needs a lossless download provider (FLAC)'
    );
    expect(line({ state: 'needsLosslessProvider' })).toBe('Needs a lossless download provider');
    expect(line({ state: 'kept' })).toBe('Kept as clean edit');
    expect(
      line({
        state: 'notFound',
        detail: 'the downloaded file is also the clean edit'
      })
    ).toBe('No explicit version yet: the downloaded file is also the clean edit');
  });

  it('describes automatic replacement accurately for configured providers', () => {
    expect(automaticReplacementDescription(false, false)).toContain('No download provider');
    expect(automaticReplacementDescription(true, false)).toBe(
      'Replaces managed lossy clean edits automatically. Add a lossless provider for FLAC files.'
    );
    expect(automaticReplacementDescription(true, true)).toContain(
      'Replaces managed clean edits automatically'
    );
  });

  it('shows Retry only for eligible or failed active rows', () => {
    expect(shouldShowRetry(item({ canRetry: true, explicitVersion: { state: 'notFound' } }))).toBe(
      true
    );
    expect(shouldShowRetry(item({ canRetry: true, explicitVersion: { state: 'retrying' } }))).toBe(
      true
    );
    expect(
      shouldShowRetry(item({ canRetry: false, explicitVersion: { state: 'searching' } }))
    ).toBe(false);
    expect(
      shouldShowRetry(
        item({ canRetry: false, explicitVersion: { state: 'needsLosslessProvider' } })
      )
    ).toBe(false);
    expect(shouldShowRetry(item({ canRetry: false, explicitVersion: { state: 'ownFile' } }))).toBe(
      false
    );
    expect(
      shouldShowRetry(item({ kept: true, canRetry: false, explicitVersion: { state: 'kept' } }))
    ).toBe(false);
    expect(shouldShowRetry(item({ canRetry: true, explicitVersion: null }))).toBe(true);
  });
});

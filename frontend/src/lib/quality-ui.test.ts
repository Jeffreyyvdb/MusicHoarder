import { describe, expect, it } from 'vitest';
import { classifyBucket, issueLabel } from './quality-ui';

describe('classifyBucket', () => {
  it('mirrors the backend buckets', () => {
    expect(classifyBucket('NeedsReview', 'Excellent')).toBe('flagged');
    expect(classifyBucket('Matched', 'Wrong')).toBe('silent');
    expect(classifyBucket('Matched', 'Questionable')).toBe('silent');
    expect(classifyBucket('Matched', 'Excellent')).toBe('verified');
    expect(classifyBucket('Matched', 'Good')).toBe('other');
    expect(classifyBucket(null, undefined)).toBe('other');
  });
});

describe('issueLabel', () => {
  it('turns a grader code into words', () => {
    expect(issueLabel('wrong_recording')).toBe('Wrong recording');
    expect(issueLabel('artist_changed')).toBe('Artist changed');
    expect(issueLabel('year__missing_')).toBe('Year missing');
    expect(issueLabel('')).toBe('');
  });
});

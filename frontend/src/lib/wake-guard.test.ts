import { describe, expect, it } from 'vitest';
import { appliesTo } from './wake-guard';

describe('appliesTo', () => {
  it('guards a computer only', () => {
    expect(appliesTo('computer')).toBe(true);
    expect(appliesTo('phone')).toBe(false);
    expect(appliesTo('tablet')).toBe(false);
    expect(appliesTo('unknown')).toBe(false);
  });
});

import { describe, expect, it } from 'vitest';
import { cn } from './utils.ts';

describe('shared focus-ring utilities and --ring-destructive tokens', () => {
  it('resolves focus-ring utility conflicts cleanly in cn()', () => {
    expect(cn('focus-ring', 'focus-ring-destructive')).toBe('focus-ring-destructive');
    expect(cn('focus-ring', 'focus-ring-inset')).toBe('focus-ring-inset');
  });
});

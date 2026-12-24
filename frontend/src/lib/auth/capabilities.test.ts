import { describe, expect, it } from 'vitest';
import { canEditLibrary } from '#lib/auth/capabilities.ts';

describe('canEditLibrary', () => {
  it('is everyone signed in but the shared demo', () => {
    expect(canEditLibrary({ role: 'Admin' })).toBe(true);
    expect(canEditLibrary({ role: 'Member' })).toBe(true);
    expect(canEditLibrary({ role: 'Demo' })).toBe(false);
    expect(canEditLibrary(null)).toBe(false);
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';

const platform = vi.hoisted(() => ({ sources: true }));
vi.mock('#lib/native/ios-limits.ts', () => ({ offersMusicSources: () => platform.sources }));

const { songFixes } = await import('#lib/library/song-fixes.ts');

const member = { role: 'Member' as const, isAdmin: false };
const admin = { role: 'Admin' as const, isAdmin: true };
const downloaded = { originKind: 'Downloaded' as const, sharedByUserId: null };

afterEach(() => {
  platform.sources = true;
});

describe('songFixes', () => {
  it('lets a member report and remove their own download', () => {
    expect(songFixes(member, downloaded)).toEqual({ report: true, remove: true });
  });

  it('offers nothing on a song somebody shared, nor to the demo', () => {
    const none = { report: false, remove: false };
    expect(songFixes(member, { ...downloaded, sharedByUserId: 'someone' })).toEqual(none);
    expect(songFixes(admin, { ...downloaded, sharedByUserId: 'someone' })).toEqual(none);
    expect(songFixes({ role: 'Demo', isAdmin: false }, downloaded)).toEqual(none);
    expect(songFixes(null, downloaded)).toEqual(none);
  });

  it('gives an admin the report, which deletes the file, and not a bare removal', () => {
    expect(songFixes(admin, downloaded)).toEqual({ report: true, remove: false });
    expect(songFixes(admin, { ...downloaded, originKind: 'Scanned' }).report).toBe(false);
  });

  it('keeps removal in the iOS app, without the way to fetch another', () => {
    platform.sources = false;
    expect(songFixes(member, downloaded)).toEqual({ report: false, remove: true });
  });
});

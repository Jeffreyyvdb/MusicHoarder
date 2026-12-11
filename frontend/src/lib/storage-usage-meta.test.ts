import { describe, expect, it } from 'vitest';
import type { StorageCategoryKey } from './api-client';
import { categoryMeta } from './storage-usage-meta';

const ALL_KEYS: StorageCategoryKey[] = [
  'library',
  'source',
  'staging',
  'synced',
  'soulseekStaging',
  'videos',
  'covers',
  'thumbnailCache',
  'playlists',
  'untracked',
  'temp',
  'other'
];

describe('categoryMeta', () => {
  it('uses plain-language descriptions for Soulseek staging and exported playlists', () => {
    expect(categoryMeta('soulseekStaging').description).toBe('Completed downloads from Soulseek');
    expect(categoryMeta('playlists').description).toBe('Exported playlist files');
  });

  it('never exposes daemon names or raw file extensions in category descriptions', () => {
    for (const key of ALL_KEYS) {
      const { label, description } = categoryMeta(key);
      expect(label).not.toMatch(/slskd|m3u8/i);
      expect(description).not.toMatch(/slskd|m3u8/i);
    }
  });
});

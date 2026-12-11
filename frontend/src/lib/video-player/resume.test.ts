import { describe, expect, it } from 'vitest';
import {
  RESUME_MAX_AGE_MS,
  RESUME_MAX_ENTRIES,
  RESUME_STORAGE_KEY,
  readResume,
  saveResume
} from './resume.ts';

function memoryStorage() {
  const data = new Map<string, string>();
  return {
    getItem: (key: string) => data.get(key) ?? null,
    setItem: (key: string, value: string) => void data.set(key, value),
    data
  };
}

describe('video resume positions', () => {
  it('picks up where the video was left', () => {
    const storage = memoryStorage();
    saveResume('song:1', 83.6, 240, 1000, storage);
    expect(readResume('song:1', 240, 2000, storage)).toBe(83);
    expect(readResume('song:2', 240, 2000, storage)).toBeNull();
  });

  it('forgets a position near the start or the end', () => {
    const storage = memoryStorage();
    saveResume('song:1', 83, 240, 1000, storage);
    saveResume('song:1', 4, 240, 2000, storage);
    expect(readResume('song:1', 240, 3000, storage)).toBeNull();
    saveResume('song:1', 83, 240, 4000, storage);
    saveResume('song:1', 230, 240, 5000, storage);
    expect(readResume('song:1', 240, 6000, storage)).toBeNull();
  });

  it('forgets an old position and prunes expired entries on write', () => {
    const storage = memoryStorage();
    saveResume('song:1', 83, 240, 0, storage);
    const afterExpiry = RESUME_MAX_AGE_MS + 1;
    expect(readResume('song:1', 240, afterExpiry, storage)).toBeNull();
    saveResume('song:2', 42, 240, afterExpiry, storage);
    expect(JSON.parse(storage.getItem(RESUME_STORAGE_KEY) ?? '{}')).toEqual({
      'song:2': { t: 42, at: afterExpiry }
    });
  });

  it('keeps only the newest entries', () => {
    const storage = memoryStorage();
    for (let i = 0; i <= RESUME_MAX_ENTRIES; i++) saveResume(`song:${i}`, 60, 240, i, storage);
    expect(readResume('song:0', 240, RESUME_MAX_ENTRIES, storage)).toBeNull();
    expect(readResume(`song:${RESUME_MAX_ENTRIES}`, 240, RESUME_MAX_ENTRIES, storage)).toBe(60);
  });

  it('survives garbage and storage that throws', () => {
    const storage = memoryStorage();
    storage.setItem(RESUME_STORAGE_KEY, 'not json');
    expect(readResume('song:1', 240, 0, storage)).toBeNull();
    const throwing = {
      getItem: () => {
        throw new Error('blocked');
      },
      setItem: () => {
        throw new Error('blocked');
      }
    };
    expect(() => saveResume('song:1', 60, 240, 0, throwing)).not.toThrow();
    expect(readResume('song:1', 240, 0, throwing)).toBeNull();
  });
});

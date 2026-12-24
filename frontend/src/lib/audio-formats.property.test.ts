import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { createUnplayableFormats, needsConversion } from './audio-formats.ts';

const knownFormat = fc.constantFrom(
  'mp3',
  'm4a',
  'aac',
  'flac',
  'wav',
  'ogg',
  'opus',
  'wma',
  'aiff',
  'aif'
);
const anyFormat = fc.oneof(knownFormat, fc.stringMatching(/^[a-z0-9]{1,6}$/));
const claim = fc.constantFrom('maybe', 'probably');
const formats = fc.uniqueArray(anyFormat, { maxLength: 6 });

function memoryStorage(): Storage {
  const items = new Map<string, string>();
  return {
    get length() {
      return items.size;
    },
    clear: () => items.clear(),
    getItem: (key) => items.get(key) ?? null,
    key: (index) => [...items.keys()][index] ?? null,
    removeItem: (key) => void items.delete(key),
    setItem: (key, value) => void items.set(key, value)
  };
}

describe('audio formats (bbeb961a)', () => {
  it('a format the browser says it cannot play is always decoded on the server', async () => {
    await fc.assert(
      fc.property(knownFormat, (format) => {
        expect(needsConversion(format, () => '', new Set())).toBe(true);
      })
    );
  });

  it('a format the browser claims and never failed is streamed as it is', async () => {
    await fc.assert(
      fc.property(anyFormat, claim, (format, answer) => {
        expect(needsConversion(format, () => answer, new Set())).toBe(false);
      })
    );
  });

  it('a format that once failed is decoded whatever the browser claims', async () => {
    await fc.assert(
      fc.property(anyFormat, claim, (format, answer) => {
        expect(needsConversion(format, () => answer, new Set([format]))).toBe(true);
      })
    );
  });

  it('what one browser build failed to play is never held against another', async () => {
    await fc.assert(
      fc.property(formats, fc.string(), fc.string(), (failed, agent, otherAgent) => {
        fc.pre(agent !== otherAgent);
        const storage = memoryStorage();
        const first = createUnplayableFormats(storage, agent);
        for (const format of failed) first.add(format);

        const again = createUnplayableFormats(storage, agent);
        const elsewhere = createUnplayableFormats(storage, otherAgent);
        for (const format of failed) {
          expect(again.has(format)).toBe(true);
          expect(elsewhere.has(format)).toBe(false);
        }
      })
    );
  });
});

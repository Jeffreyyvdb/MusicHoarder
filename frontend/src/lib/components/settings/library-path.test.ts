import { describe, expect, it } from 'vitest';
import { byFolder, insertAt, pathPresets } from '#lib/components/settings/library-path.ts';

describe('library path card', () => {
  it('replaces the selected text and leaves the cursor behind the placeholder', () => {
    expect(insertAt('{album}/xx', '{title}', 8, 10)).toEqual({
      text: '{album}/{title}',
      cursor: 15
    });
  });

  it('lists the files of a folder together', () => {
    expect(byFolder(['A/B/1.flac', 'A/B/2.flac', 'C/D/1.flac'])).toEqual([
      { folder: 'A/B', files: ['1.flac', '2.flac'] },
      { folder: 'C/D', files: ['1.flac'] }
    ]);
  });

  it('offers what the server calls the default first', () => {
    expect(pathPresets('{albumartist}/{album}/{title}')[0].template).toBe(
      '{albumartist}/{album}/{title}'
    );
  });
});

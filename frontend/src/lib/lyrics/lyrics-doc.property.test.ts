import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { createLyricsDoc, type LyricsDocApi } from './lyrics-doc.svelte.ts';

const noNetwork: LyricsDocApi = {
  fetchTrackLyrics: () => Promise.reject(new Error('unexpected fetch')),
  recheckSongLyrics: () => Promise.reject(new Error('unexpected recheck')),
  verifyLyricsTiming: () => Promise.reject(new Error('unexpected verify'))
};

// A run of what the panel is handed: a song and its lyric text. Few ids, so the same song is
// often handed in several times in a row (a refresh of its props) between real track changes.
const handedIn = fc.array(
  fc.record({
    songId: fc.integer({ min: 1, max: 3 }),
    plain: fc.stringMatching(/^[a-z]{1,6}$/)
  }),
  { minLength: 1, maxLength: 12 }
);

describe('lyrics document follows the song (#199)', () => {
  it('shows the text the current song was opened with, through track changes and prop refreshes', async () => {
    await fc.assert(
      fc.property(handedIn, (steps) => {
        let input = steps[0];
        const doc = createLyricsDoc({
          songId: () => input.songId,
          synced: () => undefined,
          plain: () => input.plain,
          hasSynced: () => false,
          hasPlain: () => true,
          status: () => 'Fetched',
          api: noNetwork
        });
        let openedWith = steps[0].plain;
        steps.forEach((step, i) => {
          if (i > 0 && step.songId !== steps[i - 1].songId) openedWith = step.plain;
          input = step;
          doc.syncToSong();
          expect(doc.plain).toBe(openedWith);
        });
      })
    );
  });
});

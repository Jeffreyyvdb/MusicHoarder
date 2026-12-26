/**
 * Album-view preferences — cross-album UI prefs for the album detail page that
 * should "stick" as the user browses from one album to the next (and survive a
 * reload), rather than resetting per album.
 *
 * Currently just `hideMissing`: when true, the tracklist collapses to the songs
 * the user owns, hiding the greyed-out canonical tracks they're missing. The
 * value is module-level reactive state so every AlbumPage instance shares it,
 * and mirrored to localStorage (`mh:` prefix convention, see pipeline-overlay).
 */

import { readFlag, writeFlag } from '#lib/stored-flag.ts';

const STORAGE_KEY = 'mh:album-hide-missing';

let hideMissing = $state(readFlag(STORAGE_KEY, false));

export const albumViewPrefs = {
  get hideMissing() {
    return hideMissing;
  },
  toggleHideMissing() {
    hideMissing = !hideMissing;
    writeFlag(STORAGE_KEY, hideMissing);
  }
};

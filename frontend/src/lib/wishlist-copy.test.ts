import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import {
  isWishlistDownloadDisabled,
  retryFailedSummary,
  wishlistCountLabel,
  wishlistDownloadDisabledReason
} from '#lib/wishlist-copy.ts';

const HERE = dirname(fileURLToPath(import.meta.url));

describe('wishlistCountLabel', () => {
  it('counts an unfiltered list as tracks, whatever state they are in', () => {
    expect(wishlistCountLabel(6, null)).toBe('6 tracks');
    expect(wishlistCountLabel(1, null)).toBe('1 track');
  });

  it('names a filtered list by its filter', () => {
    expect(wishlistCountLabel(6, 'Downloaded')).toBe('6 downloaded');
  });
});

describe('retryFailedSummary', () => {
  it('points an admin at Download now, as before', () => {
    expect(retryFailedSummary({ reset: 3 }, true)).toBe(
      'Requeued 3 items — use “Download now” to retry.'
    );
  });

  it('never sends anyone else to Download now, which they do not have', () => {
    const message = retryFailedSummary({ reset: 2, leftOut: 0 }, false);

    expect(message).not.toContain('Download now');
    expect(message).toBe('Requeued 2 items. They download on the server’s next run.');
  });

  it('says how many the request limit kept back', () => {
    expect(retryFailedSummary({ reset: 1, leftOut: 3 }, false)).toBe(
      'Requeued 1 item. They download on the server’s next run. 3 others stayed failed: you have as many requests waiting as this server allows.'
    );
    expect(retryFailedSummary({ reset: 0, leftOut: 1 }, false)).toBe(
      'Nothing to retry. 1 other stayed failed: you have as many requests waiting as this server allows.'
    );
  });
});

describe('isWishlistDownloadDisabled', () => {
  it('disables Download now until downloadsEnabled is explicitly true', () => {
    expect(
      isWishlistDownloadDisabled({
        downloadsEnabled: null,
        triggering: false,
        downloadingNow: false
      })
    ).toBe(true);
    expect(
      isWishlistDownloadDisabled({
        downloadsEnabled: false,
        triggering: false,
        downloadingNow: false
      })
    ).toBe(true);
    expect(
      isWishlistDownloadDisabled({
        downloadsEnabled: true,
        triggering: false,
        downloadingNow: false
      })
    ).toBe(false);
  });

  it('disables Download now while a trigger or download run is in progress', () => {
    expect(
      isWishlistDownloadDisabled({
        downloadsEnabled: true,
        triggering: true,
        downloadingNow: false
      })
    ).toBe(true);
    expect(
      isWishlistDownloadDisabled({
        downloadsEnabled: true,
        triggering: false,
        downloadingNow: true
      })
    ).toBe(true);
  });

  it('gates both compact and desktop Download now buttons in WishlistV2.svelte', () => {
    const src = readFileSync(resolve(HERE, 'components/v2/WishlistV2.svelte'), 'utf8');
    const matches = src.match(/disabled=\{downloadDisabled\}/g) ?? [];
    expect(matches.length).toBe(2);
    expect(src).toContain('downloadsEnabled === false');
    expect(src).not.toContain('MusicEnricher:EnableWishlistDownloads');
  });
});

describe('wishlistDownloadDisabledReason', () => {
  it('explains when settings are still loading', () => {
    expect(
      wishlistDownloadDisabledReason({
        downloadsEnabled: null,
        settingsStatus: 'loading'
      })
    ).toBe('Checking download settings…');
  });

  it('explains when settings failed to load', () => {
    expect(
      wishlistDownloadDisabledReason({
        downloadsEnabled: null,
        settingsStatus: 'error'
      })
    ).toBe("Couldn't verify download settings. Retry in Downloads.");
  });

  it('explains when downloads are disabled in server configuration', () => {
    expect(
      wishlistDownloadDisabledReason({
        downloadsEnabled: false,
        settingsStatus: 'ready'
      })
    ).toBe('Wishlist downloads are turned off in server configuration.');
  });

  it('omits a disabled reason when downloads are enabled', () => {
    expect(
      wishlistDownloadDisabledReason({
        downloadsEnabled: true,
        settingsStatus: 'ready'
      })
    ).toBeUndefined();
    expect(
      wishlistDownloadDisabledReason({
        downloadsEnabled: true,
        settingsStatus: 'error'
      })
    ).toBeUndefined();
  });

  it('wires section error rows, distinct announce channels, desktop skeletons, and combined retry in WishlistV2.svelte', () => {
    const src = readFileSync(resolve(HERE, 'components/v2/WishlistV2.svelte'), 'utf8');
    expect(src).toContain('wishlistDownloadDisabledReason({ downloadsEnabled, settingsStatus })');
    expect(src).toContain('announceChannel="wishlist-settings-error"');
    expect(src).toContain('announceChannel="wishlist-sources-error"');
    expect(src).toContain('announceChannel="wishlist-loading"');
    expect(src).toContain('<SkeletonRegion');
    expect(src).toContain('onRetry={retryWishlistLoad}');
    expect(src).toContain('showDownloadsError');
    expect(src).toContain('showSourcesError');
  });
});

import { describe, expect, it } from 'vitest';
import {
  isWishlistDownloadDisabled,
  retryFailedSummary,
  wishlistDownloadDisabledReason
} from '#lib/wishlist-copy.ts';

describe('retryFailedSummary', () => {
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
});

describe('wishlistDownloadDisabledReason', () => {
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
});

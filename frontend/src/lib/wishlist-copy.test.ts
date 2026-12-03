import { describe, expect, it } from 'vitest';
import { retryFailedSummary, wishlistCountLabel } from '#lib/wishlist-copy.ts';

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

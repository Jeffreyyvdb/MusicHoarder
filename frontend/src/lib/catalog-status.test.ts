import { describe, expect, it } from 'vitest';
import { wishlistLabel } from '#lib/catalog-status.ts';

describe('wishlistLabel', () => {
  it('offers Add again after a download that produced no file', () => {
    expect(wishlistLabel('Failed')).toBeNull();
    expect(wishlistLabel('NotFound')).toBeNull();
  });

  it('treats a status it does not know as already on the wishlist', () => {
    expect(wishlistLabel('SomethingNew')).toBe('In wishlist');
  });
});

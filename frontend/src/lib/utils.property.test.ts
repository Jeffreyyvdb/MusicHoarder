import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { cn } from './utils.ts';

const customSize = fc.constantFrom(
  'text-nav',
  'text-nav-sm',
  'text-nav-xs',
  'text-nav-count',
  'text-nav-badge',
  'text-large-title',
  'text-title-1',
  'text-title-2',
  'text-title-3',
  'text-headline',
  'text-body',
  'text-callout',
  'text-subheadline',
  'text-footnote',
  'text-caption-1',
  'text-caption-2'
);
const color = fc.constantFrom(
  'text-muted-foreground',
  'text-primary',
  'text-foreground',
  'text-destructive-text',
  'text-red-500',
  'text-white'
);
const other = fc.constantFrom('font-medium', 'px-2', 'rounded-full', 'truncate', 'tabular-nums');

describe('cn and the custom type scale (#399)', () => {
  it('keeps a custom text size beside any text colour, in either order', () => {
    fc.assert(
      fc.property(
        customSize,
        color,
        fc.array(other, { maxLength: 3 }),
        fc.boolean(),
        (size, tint, rest, sizeFirst) => {
          const classes = cn(...(sizeFirst ? [size, ...rest, tint] : [tint, ...rest, size])).split(
            ' '
          );
          expect(classes).toContain(size);
          expect(classes).toContain(tint);
        }
      )
    );
  });

  it('collapses two text sizes to the last one, custom or stock', () => {
    const anySize = fc.oneof(customSize, fc.constantFrom('text-sm', 'text-xs', 'text-lg'));
    fc.assert(
      fc.property(anySize, anySize, color, (first, last, tint) => {
        fc.pre(first !== last);
        const classes = cn(first, tint, last).split(' ');
        expect(classes).toContain(last);
        expect(classes).not.toContain(first);
        expect(classes).toContain(tint);
      })
    );
  });
});

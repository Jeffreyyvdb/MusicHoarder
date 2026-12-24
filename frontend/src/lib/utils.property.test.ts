import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { badgeVariants } from '#lib/components/ui/badge/index.ts';
import { buttonVariants } from '#lib/components/ui/button/index.ts';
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
  it('keeps a custom text size beside any text colour, in either order', async () => {
    await fc.assert(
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

  it('collapses two text sizes to the last one, custom or stock', async () => {
    const anySize = fc.oneof(customSize, fc.constantFrom('text-sm', 'text-xs', 'text-lg'));
    await fc.assert(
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

const BUTTON_VARIANTS = [
  'default',
  'outline',
  'gray',
  'tinted',
  'bordered',
  'secondary',
  'ghost',
  'subtle',
  'destructive',
  'link'
] as const;
const BUTTON_SIZES = [
  'default',
  'xs',
  'sm',
  'lg',
  'icon',
  'icon-xs',
  'icon-sm',
  'icon-lg',
  'pill'
] as const;
const BADGE_VARIANTS = [
  'default',
  'secondary',
  'destructive',
  'warning',
  'tinted',
  'outline',
  'ghost',
  'link'
] as const;

describe('variant recipes and the custom type scale (#591)', () => {
  it('a button keeps a custom text size beside a text colour, whatever its variant and size', async () => {
    await fc.assert(
      fc.property(
        fc.constantFrom(...BUTTON_VARIANTS),
        fc.constantFrom(...BUTTON_SIZES),
        customSize,
        color,
        (variant, size, textSize, tint) => {
          const classes = buttonVariants({ variant, size, class: `${textSize} ${tint}` }).split(
            ' '
          );
          expect(classes).toContain(textSize);
          expect(classes).toContain(tint);
        }
      )
    );
  });

  it('a badge keeps its own text style beside any variant’s or caller’s colour', async () => {
    await fc.assert(
      fc.property(
        fc.constantFrom(...BADGE_VARIANTS),
        fc.option(color, { nil: undefined }),
        (variant, tint) => {
          const classes = badgeVariants({ variant, class: tint }).split(' ');
          expect(classes).toContain('text-caption-1');
          if (tint) expect(classes).toContain(tint);
        }
      )
    );
  });
});

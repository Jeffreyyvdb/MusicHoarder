import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { cleanDisplayName } from './formatters.ts';

const printable = fc.stringMatching(/^[A-Za-z0-9 ()&'.,é ü ñ 日本-]{1,24}$/);
/** Control, format, private-use: code points with no glyph. */
const nonPrintable = fc
  .constantFrom(0x00, 0x07, 0x1b, 0x7f, 0x85, 0x200b, 0x200e, 0xfeff, 0xe000, 0xf8ff)
  .map((codePoint) => String.fromCodePoint(codePoint));

describe('cleanDisplayName (#112)', () => {
  it('drops every code point with no glyph and keeps the printable text around it', async () => {
    await fc.assert(
      fc.property(
        fc.array(fc.tuple(printable, fc.option(nonPrintable, { nil: '' })), {
          minLength: 1,
          maxLength: 5
        }),
        (parts) => {
          const name = parts.map(([text, junk]) => junk + text).join('');
          const clean = parts.map(([text]) => text).join('');
          expect(cleanDisplayName(name)).toBe(clean.trim());
          expect(cleanDisplayName(name)).not.toMatch(/\p{C}/u);
        }
      )
    );
  });
});

import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { matchesQuery } from './match-query.fixture.ts';

const word = fc.stringMatching(/^[a-z0-9]{1,8}$/);
const separator = fc.constantFrom(' ', ' (', ') ', ' - ', ', ', ' & ', '/', ' feat. ');
const field = fc
  .array(fc.tuple(word, separator), { minLength: 1, maxLength: 6 })
  .map((parts) => parts.map(([w, sep]) => w + sep).join(''));

describe('search terms (3ceec181)', () => {
  it('a row matches any words taken from any of its fields, in any order', async () => {
    await fc.assert(
      fc.property(
        fc
          .array(field, { minLength: 1, maxLength: 3 })
          .chain((fields) =>
            fc.tuple(
              fc.constant(fields),
              fc.shuffledSubarray(fields.flatMap((f) => f.split(/[^a-z0-9]+/).filter(Boolean)))
            )
          ),
        ([fields, picked]) => {
          expect(matchesQuery(picked.join(' '), ...fields)).toBe(true);
        }
      )
    );
  });

  it('a term found in no field rules the row out', async () => {
    await fc.assert(
      fc.property(fc.array(field, { minLength: 1, maxLength: 3 }), word, (fields, extra) => {
        fc.pre(!fields.some((f) => f.includes(extra)));
        expect(matchesQuery(`${fields[0]} ${extra}`, ...fields)).toBe(false);
      })
    );
  });

  it('accents in a field never stop an unaccented query matching', async () => {
    const accented = fc.constantFrom('é', 'è', 'ñ', 'ü', 'ô', 'å');
    await fc.assert(
      fc.property(word, accented, word, (before, mark, after) => {
        const plain = mark.normalize('NFD')[0];
        expect(matchesQuery(before + plain + after, before + mark + after)).toBe(true);
      })
    );
  });
});

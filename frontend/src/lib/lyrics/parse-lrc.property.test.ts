import * as fc from 'fast-check';
import { describe, expect, it } from 'vitest';

import { parseLrc, type LrcLine } from './parse-lrc.ts';

type Stamp = { text: string; timeMs: number };

const stamp: fc.Arbitrary<Stamp> = fc
  .integer({ min: 1, max: 3 })
  .chain((minuteWidth) =>
    fc.record({
      minutes: fc.integer({ min: 0, max: 10 ** minuteWidth - 1 }),
      minuteWidth: fc.constant(minuteWidth),
      seconds: fc.integer({ min: 0, max: 59 }),
      padSeconds: fc.boolean(),
      fraction: fc.option(fc.stringMatching(/^\d{1,3}$/), { nil: null }),
      separator: fc.constantFrom('.', ':')
    })
  )
  .map(({ minutes, minuteWidth, seconds, padSeconds, fraction, separator }) => {
    const mm = String(minutes).padStart(minuteWidth, '0');
    const ss = padSeconds ? String(seconds).padStart(2, '0') : String(seconds);
    const tail = fraction === null ? '' : `${separator}${fraction}`;
    const fracMs = fraction === null ? 0 : Number(fraction.padEnd(3, '0'));
    return { text: `[${mm}:${ss}${tail}]`, timeMs: minutes * 60_000 + seconds * 1000 + fracMs };
  });

const lyric = fc
  .array(fc.stringMatching(/^[a-z']{1,8}$/), { maxLength: 6 })
  .map((words) => words.join(' '));

const timedLine = fc.record({
  stamps: fc.array(stamp, { minLength: 1, maxLength: 3 }),
  lead: fc.constantFrom('', ' '),
  text: lyric
});

const metadataLine = fc.constantFrom('[ar:Artist]', '[ti:Title]', '[length:3:21]', '', 'plain');

describe('LRC timestamps (#188)', () => {
  it('every timestamp tag yields one line at its time, whatever the tag style or line ending', async () => {
    await fc.assert(
      fc.property(
        fc.array(fc.oneof(timedLine, metadataLine), { minLength: 1, maxLength: 12 }),
        fc.constantFrom('\n', '\r\n'),
        (lines, eol) => {
          const raw = lines
            .map((line) =>
              typeof line === 'string'
                ? line
                : line.stamps.map((s) => s.text).join('') + line.lead + line.text
            )
            .join(eol);
          const expected: LrcLine[] = lines
            .flatMap((line) =>
              typeof line === 'string'
                ? []
                : line.stamps.map((s) => ({ timeMs: s.timeMs, text: line.text.trim() }))
            )
            .sort((a, b) => a.timeMs - b.timeMs);

          expect(parseLrc(raw)).toEqual(expected);
        }
      )
    );
  });
});

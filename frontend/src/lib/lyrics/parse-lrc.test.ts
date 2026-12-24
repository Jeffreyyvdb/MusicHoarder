import { describe, expect, it } from 'vitest';
import { parseLrc, parseLrcWithUntimed, UNTIMED_LINES_MARKER } from './parse-lrc';

describe('parseLrcWithUntimed', () => {
  it('keeps the untagged lines of a partial LRC, untimed, between their timed neighbours', () => {
    const lrc = `${UNTIMED_LINES_MARKER}\n[00:10.00]Heard first\nNot heard\r\n[00:14.50]Heard again\nLast, not heard`;
    expect(parseLrcWithUntimed(lrc)).toEqual([
      { timeMs: 10000, text: 'Heard first' },
      { timeMs: null, text: 'Not heard' },
      { timeMs: 14500, text: 'Heard again' },
      { timeMs: null, text: 'Last, not heard' }
    ]);
  });

  it('keeps a tag-shaped lyric line and skips blank rows in a partial LRC', () => {
    // The server drops an LRC's metadata before writing a partial one, so `[Verse: 1]` here is a lyric line.
    const lrc = `${UNTIMED_LINES_MARKER}\n[Verse: 1]\n\n[00:01.00]a\n  \nb`;
    expect(parseLrcWithUntimed(lrc)).toEqual([
      { timeMs: null, text: '[Verse: 1]' },
      { timeMs: 1000, text: 'a' },
      { timeMs: null, text: 'b' }
    ]);
  });

  it('parses any other LRC exactly as parseLrc does, untagged lines dropped', () => {
    const lrc = '[00:15.00]Second\nCredits line\n[00:12.00]First';
    expect(parseLrcWithUntimed(lrc)).toEqual(parseLrc(lrc));
  });

  it('lets an ordinary reader see only the heard lines of a partial LRC', () => {
    const lrc = `${UNTIMED_LINES_MARKER}\n[00:10.00]Heard\nNot heard`;
    expect(parseLrc(lrc)).toEqual([{ timeMs: 10000, text: 'Heard' }]);
  });
});

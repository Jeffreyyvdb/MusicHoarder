import { describe, expect, it } from 'vitest';
import { buildCaptionsVtt, formatVttTimestamp } from './captions-vtt.ts';

describe('formatVttTimestamp', () => {
  it('formats zero, milliseconds, minutes, and hours as HH:MM:SS.mmm', () => {
    expect(formatVttTimestamp(0)).toBe('00:00:00.000');
    expect(formatVttTimestamp(-250)).toBe('00:00:00.000');
    expect(formatVttTimestamp(1234)).toBe('00:00:01.234');
    expect(formatVttTimestamp(65_430)).toBe('00:01:05.430');
    expect(formatVttTimestamp(3_661_005)).toBe('01:01:01.005');
  });
});

describe('buildCaptionsVtt', () => {
  it('returns null for empty, whitespace-only, or untimed plain lyrics', () => {
    expect(buildCaptionsVtt('')).toBeNull();
    expect(buildCaptionsVtt('   \n\t  ')).toBeNull();
    expect(buildCaptionsVtt('Plain lyric line\nAnother line')).toBeNull();
    expect(buildCaptionsVtt('[ar:Artist]\n[ti:Title]\n[00:05.00]   ')).toBeNull();
  });

  it('builds a valid WEBVTT document using next cue and effectiveDuration for ends', () => {
    const lrc = '[00:01.50]First line\n[00:05.00]Second line\n[00:10.25]Final line';
    const vtt = buildCaptionsVtt(lrc, { durationS: 18 });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:01.500 --> 00:00:05.000\nFirst line\n\n' +
        '00:00:05.000 --> 00:00:10.250\nSecond line\n\n' +
        '00:00:10.250 --> 00:00:18.000\nFinal line\n'
    );
  });

  it('uses an empty-text LRC line as an instrumental break terminating the preceding cue', () => {
    const lrc = '[00:02.00]Verse one\n[00:06.00]\n[00:12.00]Chorus';
    const vtt = buildCaptionsVtt(lrc, { durationS: 20 });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:02.000 --> 00:00:06.000\nVerse one\n\n' +
        '00:00:12.000 --> 00:00:20.000\nChorus\n'
    );
  });

  it('shifts cues forward with a positive offsetMs including the final cue end', () => {
    const lrc = '[00:02.00]Hello\n[00:06.50]World';
    const vtt = buildCaptionsVtt(lrc, { offsetMs: 1500, durationS: 10 });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:03.500 --> 00:00:08.000\nHello\n\n' +
        '00:00:08.000 --> 00:00:11.500\nWorld\n'
    );
  });

  it('clamps shifted starts to 0 and drops cues ending at or before 0 for negative offsetMs', () => {
    const lrc = '[00:01.00]Dropped\n[00:03.00]Clamped\n[00:06.00]Kept';
    const vtt = buildCaptionsVtt(lrc, { offsetMs: -4000, durationS: 12 });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:00.000 --> 00:00:02.000\nClamped\n\n' +
        '00:00:02.000 --> 00:00:08.000\nKept\n'
    );
  });

  it('returns null when a large negative offsetMs pushes all cues to end at or before 0', () => {
    const lrc = '[00:01.00]Line one\n[00:04.00]Line two';
    expect(buildCaptionsVtt(lrc, { offsetMs: -10_000, durationS: 8 })).toBeNull();
  });

  it('falls back to a tail duration when durationS is 0 or omitted', () => {
    const lrc = '[00:05.00]Only line';
    const vtt = buildCaptionsVtt(lrc, { durationS: 0 });

    expect(vtt).toBe('WEBVTT\n\n00:00:05.000 --> 00:00:10.000\nOnly line\n');
  });

  it('merges secondarySynced lines matched by timestamp onto a second cue line', () => {
    const primary = '[00:01.00]Bonjour\n[00:04.00]Bonsoir\n[00:07.00]Au revoir';
    const secondary = '[00:01.00]Hello\n[00:07.00]Goodbye';
    const vtt = buildCaptionsVtt(primary, { durationS: 10, secondarySynced: secondary });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:01.000 --> 00:00:04.000\nBonjour\nHello\n\n' +
        '00:00:04.000 --> 00:00:07.000\nBonsoir\n\n' +
        '00:00:07.000 --> 00:00:10.000\nAu revoir\nGoodbye\n'
    );
  });

  it('merges same-length secondarySynced lines in order', () => {
    const primary = '[00:01.00]Uno\n[00:04.00]Dos';
    const secondary = '[00:01.00]One\n[00:04.00]Two';
    const vtt = buildCaptionsVtt(primary, { durationS: 8, secondarySynced: secondary });

    expect(vtt).toBe(
      'WEBVTT\n\n' +
        '00:00:01.000 --> 00:00:04.000\nUno\nOne\n\n' +
        '00:00:04.000 --> 00:00:08.000\nDos\nTwo\n'
    );
  });

  it('escapes WebVTT special characters in cue text', () => {
    const lrc = '[00:01.00]Rock & Roll <3 --> forever';
    const vtt = buildCaptionsVtt(lrc, { durationS: 5 });

    expect(vtt).toBe(
      'WEBVTT\n\n00:00:01.000 --> 00:00:05.000\nRock &amp; Roll &lt;3 --&gt; forever\n'
    );
  });
});

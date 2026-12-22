import { describe, expect, it } from 'vitest';
import {
  MAX_SCROBBLE_THRESHOLD_SECONDS,
  MIN_SCROBBLE_DURATION_SECONDS,
  ScrobbleTracker,
  scrobbleThresholdSeconds
} from './scrobble-tracker';

describe('scrobbleThresholdSeconds', () => {
  it('returns null for tracks shorter than 30 seconds', () => {
    expect(scrobbleThresholdSeconds(0)).toBeNull();
    expect(scrobbleThresholdSeconds(29.9)).toBeNull();
    expect(scrobbleThresholdSeconds(Number.NaN)).toBeNull();
  });

  it('uses 50% for tracks up to 8 minutes and caps at 4 minutes for longer tracks', () => {
    expect(scrobbleThresholdSeconds(MIN_SCROBBLE_DURATION_SECONDS)).toBe(15);
    expect(scrobbleThresholdSeconds(200)).toBe(100);
    expect(scrobbleThresholdSeconds(480)).toBe(240);
    expect(scrobbleThresholdSeconds(900)).toBe(MAX_SCROBBLE_THRESHOLD_SECONDS);
  });
});

describe('ScrobbleTracker', () => {
  it('sends Now Playing on start and submits no scrobble when skipped at 10 seconds', () => {
    const tracker = new ScrobbleTracker();
    const start = new Date('2026-06-01T12:00:00.000Z');
    expect(tracker.startTrack(42, 200, start)).toBe(true);

    for (let s = 0; s <= 10; s += 1) {
      expect(tracker.recordProgress(42, s, 200, true)).toBeNull();
    }

    // Switching to another track resets accumulated progress
    expect(tracker.startTrack(43, 200, new Date('2026-06-01T12:00:11.000Z'))).toBe(true);
    expect(tracker.recordProgress(42, 110, 200, true)).toBeNull();
  });

  it('never scrobbles tracks shorter than 30 seconds even when played to completion', () => {
    const tracker = new ScrobbleTracker();
    tracker.startTrack(7, 25, new Date('2026-06-01T12:00:00.000Z'));

    for (let s = 0; s <= 25; s += 1) {
      expect(tracker.recordProgress(7, s, 25, true)).toBeNull();
    }
  });

  it('submits exactly one scrobble once 50% of a normal track is played', () => {
    const tracker = new ScrobbleTracker();
    const start = new Date('2026-06-01T12:00:00.000Z');
    tracker.startTrack(10, 180, start);

    let submitted = null;
    for (let s = 0; s <= 180; s += 1) {
      const res = tracker.recordProgress(10, s, 180, true);
      if (res) {
        expect(submitted).toBeNull();
        submitted = res;
      }
    }

    expect(submitted).toEqual({
      songId: 10,
      playedAtUtc: start.toISOString(),
      listenedSeconds: 90
    });
  });

  it('submits at 4 minutes (240s) for a 10-minute track', () => {
    const tracker = new ScrobbleTracker();
    const start = new Date('2026-06-01T12:00:00.000Z');
    tracker.startTrack(99, 600, start);

    let submittedAt: number | null = null;
    for (let s = 0; s <= 300; s += 1) {
      const res = tracker.recordProgress(99, s, 600, true);
      if (res) {
        submittedAt = s;
        expect(res.listenedSeconds).toBe(240);
      }
    }

    expect(submittedAt).toBe(240);
  });

  it('ignores large forward seeks when accumulating listened time', () => {
    const tracker = new ScrobbleTracker();
    tracker.startTrack(5, 200, new Date('2026-06-01T12:00:00.000Z'));

    expect(tracker.recordProgress(5, 0, 200, true)).toBeNull();
    expect(tracker.recordProgress(5, 2, 200, true)).toBeNull();
    // User seeks straight to 150s — must not count as 148s of listening
    expect(tracker.recordProgress(5, 150, 200, true)).toBeNull();
    expect(tracker.recordProgress(5, 152, 200, true)).toBeNull();
  });
});

import { describe, expect, it } from 'vitest';
import { createVideoFollower, type FollowInput } from './video-follow.ts';

/** Ticks at the player store's 10 Hz, with the audio flowing at real time from `audioStart`. */
function ticks(
  from: number,
  to: number,
  audioStart: number,
  video: (now: number) => Omit<FollowInput, 'mapped' | 'now'>
) {
  const out: FollowInput[] = [];
  for (let now = from; now <= to; now += 100) {
    out.push({ ...video(now), mapped: audioStart + (now - from) / 1000, now });
  }
  return out;
}

describe('createVideoFollower', () => {
  it('holds a video in step with the audio', () => {
    const follower = createVideoFollower();
    expect(follower.step({ videoTime: 10.1, seeking: false, mapped: 10, now: 0 })).toEqual({
      kind: 'hold'
    });
  });

  it('moves a video that drifted to where the audio is', () => {
    const follower = createVideoFollower();
    expect(follower.step({ videoTime: 9, seeking: false, mapped: 10, now: 0 })).toEqual({
      kind: 'seek',
      to: 10
    });
  });

  it('never gives up when it is not asked to', () => {
    const follower = createVideoFollower();
    const steps = ticks(0, 20000, 10, () => ({ videoTime: 0, seeking: false })).map((input) =>
      follower.step(input)
    );
    expect(steps.some((step) => step.kind === 'give-up')).toBe(false);
  });

  it('gives a video a fresh window after the audio itself jumps', () => {
    // A scrub or a new position from the lock screen: the video was not too slow, the audio moved.
    const follower = createVideoFollower({ giveUpAfterS: 5 });
    for (const input of ticks(0, 4000, 10, () => ({ videoTime: 10, seeking: true }))) {
      follower.step(input);
    }
    const afterJump = ticks(4100, 8000, 100, () => ({ videoTime: 100, seeking: true })).map(
      (input) => follower.step(input)
    );
    expect(afterJump.some((step) => step.kind === 'give-up')).toBe(false);
  });

  it('forgets a slow stretch once the video is back in step', () => {
    const follower = createVideoFollower({ giveUpAfterS: 5 });
    for (const input of ticks(0, 4000, 10, () => ({ videoTime: 10, seeking: true }))) {
      follower.step(input);
    }
    follower.step({ videoTime: 14.1, seeking: false, mapped: 14.1, now: 4100 });
    const later = ticks(4200, 8000, 14.2, () => ({ videoTime: 14.1, seeking: true })).map((input) =>
      follower.step(input)
    );
    expect(later.some((step) => step.kind === 'give-up')).toBe(false);
  });

  it('starts a new song with a fresh window', () => {
    const follower = createVideoFollower({ giveUpAfterS: 5 });
    for (const input of ticks(0, 4000, 10, () => ({ videoTime: 10, seeking: true }))) {
      follower.step(input);
    }
    follower.reset();
    const next = ticks(4100, 8000, 0, () => ({ videoTime: 0, seeking: true })).map((input) =>
      follower.step(input)
    );
    expect(next.some((step) => step.kind === 'give-up')).toBe(false);
  });
});

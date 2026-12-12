import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { announceSkeletonLoading } from './announce.ts';

describe('SkeletonRegion liveAnnouncer integration', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    liveAnnouncer.reset();
  });

  it('announces politely by default on mount and when label changes', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let label = $state('Loading conversations…');

    const cleanup = $effect.root(() => {
      $effect.pre(() => {
        announceSkeletonLoading({
          announce: true,
          label,
          channel: 'chats-loading'
        });
      });

      flushSync();
      expect(spy).toHaveBeenCalledTimes(1);
      expect(spy).toHaveBeenLastCalledWith('Loading conversations…', {
        politeness: 'polite',
        channel: 'chats-loading',
        throttleMs: undefined
      });
      expect(liveAnnouncer.politeMessage).toBe('Loading conversations…');
      expect(liveAnnouncer.assertiveMessage).toBe('');

      label = 'Loading share links…';
      flushSync();
      expect(spy).toHaveBeenCalledTimes(2);
      expect(spy).toHaveBeenLastCalledWith('Loading share links…', {
        politeness: 'polite',
        channel: 'chats-loading',
        throttleMs: undefined
      });
      expect(liveAnnouncer.politeMessage).toBe('Loading share links…');
    });

    cleanup();
  });

  it('suppresses announcements when announce is false and resumes when flipped to true', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let announce = $state(false);
    let label = $state('Loading people…');

    const cleanup = $effect.root(() => {
      $effect.pre(() => {
        announceSkeletonLoading({
          announce,
          label,
          channel: 'people-picker-loading'
        });
      });

      flushSync();
      expect(spy).not.toHaveBeenCalled();
      expect(liveAnnouncer.politeMessage).toBe('');

      label = 'Still suppressed';
      flushSync();
      expect(spy).not.toHaveBeenCalled();

      announce = true;
      flushSync();
      expect(spy).toHaveBeenCalledTimes(1);
      expect(spy).toHaveBeenLastCalledWith('Still suppressed', {
        politeness: 'polite',
        channel: 'people-picker-loading',
        throttleMs: undefined
      });
      expect(liveAnnouncer.politeMessage).toBe('Still suppressed');
    });

    cleanup();
  });

  it('forwards announceChannel and throttleMs to rate-limit rapid transitions', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-01-01T00:00:00Z'));

    expect(
      announceSkeletonLoading({
        announce: true,
        label: 'Loading album grades…',
        channel: 'admin-loading',
        throttleMs: 500
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('Loading album grades…');

    vi.advanceTimersByTime(200);
    expect(
      announceSkeletonLoading({
        announce: true,
        label: 'Loading library stats…',
        channel: 'admin-loading',
        throttleMs: 500
      })
    ).toBe(false);
    expect(liveAnnouncer.politeMessage).toBe('Loading album grades…');

    vi.advanceTimersByTime(350);
    expect(
      announceSkeletonLoading({
        announce: true,
        label: 'Loading library stats…',
        channel: 'admin-loading',
        throttleMs: 500
      })
    ).toBe(true);
    expect(liveAnnouncer.politeMessage).toBe('Loading library stats…');
  });
});

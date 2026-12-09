import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { announceLoadError, formatLoadErrorAnnouncement } from './announce.ts';

describe('LoadErrorState liveAnnouncer integration', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
  });

  it('formats title with optional detail', () => {
    expect(formatLoadErrorAnnouncement("Couldn't load playlists")).toBe("Couldn't load playlists");
    expect(formatLoadErrorAnnouncement("Couldn't load playlists", null)).toBe(
      "Couldn't load playlists"
    );
    expect(formatLoadErrorAnnouncement("Couldn't load playlists", '502 Bad Gateway')).toBe(
      "Couldn't load playlists. 502 Bad Gateway"
    );
  });

  it('announces assertively on mount and when title or detail changes', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let title = $state("Couldn't load liked songs");
    let detail = $state<string | null>('Network offline');

    const cleanup = $effect.root(() => {
      $effect.pre(() => {
        announceLoadError({
          announce: true,
          title,
          detail,
          channel: 'spotify-liked-error'
        });
      });

      flushSync();
      expect(spy).toHaveBeenCalledTimes(1);
      expect(spy).toHaveBeenLastCalledWith("Couldn't load liked songs. Network offline", {
        politeness: 'assertive',
        channel: 'spotify-liked-error'
      });
      expect(liveAnnouncer.assertiveMessage).toBe("Couldn't load liked songs. Network offline");

      detail = '503 Service Unavailable';
      flushSync();
      expect(spy).toHaveBeenCalledTimes(2);
      expect(spy).toHaveBeenLastCalledWith("Couldn't load liked songs. 503 Service Unavailable", {
        politeness: 'assertive',
        channel: 'spotify-liked-error'
      });

      title = "Couldn't load playlists";
      detail = null;
      flushSync();
      expect(spy).toHaveBeenCalledTimes(3);
      expect(spy).toHaveBeenLastCalledWith("Couldn't load playlists", {
        politeness: 'assertive',
        channel: 'spotify-liked-error'
      });
      expect(liveAnnouncer.assertiveMessage).toBe("Couldn't load playlists");
    });

    cleanup();
  });

  it('suppresses announcements when announce is false', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');
    let announce = $state(false);
    let title = $state("Couldn't load discography");

    const cleanup = $effect.root(() => {
      $effect.pre(() => {
        announceLoadError({
          announce,
          title,
          detail: 'Timeout',
          channel: 'artist-discography-error'
        });
      });

      flushSync();
      expect(spy).not.toHaveBeenCalled();
      expect(liveAnnouncer.assertiveMessage).toBe('');

      title = 'Still suppressed';
      flushSync();
      expect(spy).not.toHaveBeenCalled();

      announce = true;
      flushSync();
      expect(spy).toHaveBeenCalledTimes(1);
      expect(spy).toHaveBeenLastCalledWith('Still suppressed. Timeout', {
        politeness: 'assertive',
        channel: 'artist-discography-error'
      });
    });

    cleanup();
  });
});

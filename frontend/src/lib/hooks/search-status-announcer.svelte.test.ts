import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { searchStatusAnnouncement } from '#lib/announcements.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { useSearchStatusAnnouncer } from './search-status-announcer.svelte.ts';

describe('searchStatusAnnouncement', () => {
  it.each([
    { singular: 'track', plural: 'tracks' },
    { singular: 'album', plural: 'albums' },
    { singular: 'artist', plural: 'artists' },
    { singular: 'item', plural: 'items' },
    { singular: 'playlist', plural: 'playlists' },
    { singular: 'folder', plural: 'folders' },
    { singular: 'liked song', plural: 'liked songs' },
    { singular: 'person', plural: 'people' }
  ])(
    'formats zero-match, singular, plural, and cleared-query copy for $singular/$plural',
    ({ singular, plural }) => {
      expect(
        searchStatusAnnouncement({ query: 'jazz', shown: 0, total: 12, singular, plural })
      ).toBe(`No ${plural} match "jazz".`);

      expect(
        searchStatusAnnouncement({ query: '  jazz  ', shown: 1, total: 12, singular, plural })
      ).toBe(`1 ${singular} matching "jazz".`);

      expect(
        searchStatusAnnouncement({ query: 'jazz', shown: 1234, total: 2000, singular, plural })
      ).toBe(`1,234 ${plural} matching "jazz".`);

      expect(searchStatusAnnouncement({ query: '', shown: 1, total: 1, singular, plural })).toBe(
        `Showing all 1 ${singular}.`
      );

      expect(
        searchStatusAnnouncement({ query: '   ', shown: 1500, total: 1500, singular, plural })
      ).toBe(`Showing all 1,500 ${plural}.`);

      expect(searchStatusAnnouncement({ query: '', shown: 0, total: 0, singular, plural })).toBe(
        ''
      );
    }
  );
});

describe('useSearchStatusAnnouncer', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    liveAnnouncer.reset();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    liveAnnouncer.reset();
    vi.useRealTimers();
  });

  it('stays silent on initial mount with an empty query', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    const query = $state('');
    const shown = $state(25);
    const total = $state(25);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'tracks-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'track',
        plural: 'tracks'
      });
    });

    flushSync();
    vi.advanceTimersByTime(1000);

    expect(announceSpy).not.toHaveBeenCalled();
    expect(liveAnnouncer.politeMessage).toBe('');
    cleanup();
  });

  it('stays silent on initial mount when a query is restored, then announces immediately on clear', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let query = $state('ambient');
    let shown = $state(3);
    const total = $state(40);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'albums-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'album',
        plural: 'albums'
      });
    });

    flushSync();
    vi.advanceTimersByTime(1000);
    expect(announceSpy).not.toHaveBeenCalled();

    query = '';
    shown = 40;
    flushSync();

    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenCalledWith('Showing all 40 albums.', {
      politeness: 'polite',
      channel: 'albums-search'
    });
    expect(liveAnnouncer.politeMessage).toBe('Showing all 40 albums.');
    cleanup();
  });

  it('debounces rapid typing by 250ms and announces once with the settled count', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let query = $state('');
    let shown = $state(50);
    const total = $state(50);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'library-tracks-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'track',
        plural: 'tracks'
      });
    });

    flushSync();

    query = 'b';
    shown = 20;
    flushSync();
    vi.advanceTimersByTime(100);

    query = 'bo';
    shown = 8;
    flushSync();
    vi.advanceTimersByTime(100);

    query = 'boards';
    shown = 2;
    flushSync();
    vi.advanceTimersByTime(249);
    expect(announceSpy).not.toHaveBeenCalled();

    vi.advanceTimersByTime(1);
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenCalledWith('2 tracks matching "boards".', {
      politeness: 'polite',
      channel: 'library-tracks-search'
    });
    expect(liveAnnouncer.politeMessage).toBe('2 tracks matching "boards".');
    cleanup();
  });

  it('announces zero-match states politely and announces cleared queries immediately', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let query = $state('');
    let shown = $state(12);
    const total = $state(12);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'playlists-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'playlist',
        plural: 'playlists'
      });
    });

    flushSync();

    query = 'zzzz';
    shown = 0;
    flushSync();
    vi.advanceTimersByTime(250);

    expect(announceSpy).toHaveBeenCalledWith('No playlists match "zzzz".', {
      politeness: 'polite',
      channel: 'playlists-search'
    });

    // Clearing announces immediately without waiting for the 250ms debounce.
    query = '';
    shown = 12;
    flushSync();

    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Showing all 12 playlists.', {
      politeness: 'polite',
      channel: 'playlists-search'
    });
    cleanup();
  });

  it('cancels a pending debounce timer when cleared mid-debounce or on unmount', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let query = $state('');
    let shown = $state(10);
    const total = $state(10);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'directories-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'folder',
        plural: 'folders'
      });
    });

    flushSync();

    // Start typing, then clear before 250ms elapses.
    query = 'rock';
    shown = 3;
    flushSync();
    vi.advanceTimersByTime(100);

    query = '';
    shown = 10;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('Showing all 10 folders.', {
      politeness: 'polite',
      channel: 'directories-search'
    });

    // Advance past original 250ms window — no stale 'rock' announcement should fire.
    vi.advanceTimersByTime(300);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // Start typing again, then unmount before 250ms elapses.
    query = 'jazz';
    shown = 1;
    flushSync();
    vi.advanceTimersByTime(100);

    cleanup();
    vi.advanceTimersByTime(500);
    expect(announceSpy).toHaveBeenCalledTimes(1);
  });

  it('suppresses announcements while loading or errored and announces once async results settle', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let query = $state('');
    let shown = $state(20);
    let total = $state(20);
    let loading = $state(true);
    let error = $state(false);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'discover-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'playlist',
        plural: 'playlists',
        loading: () => loading,
        error: () => error
      });
    });

    // Initial load settles — remains silent.
    flushSync();
    loading = false;
    flushSync();
    vi.advanceTimersByTime(500);
    expect(announceSpy).not.toHaveBeenCalled();

    // User searches; request enters loading state — stays silent until response arrives.
    query = 'lofi';
    loading = true;
    flushSync();
    vi.advanceTimersByTime(500);
    expect(announceSpy).not.toHaveBeenCalled();

    // Request fails — stays silent while errored.
    loading = false;
    error = true;
    flushSync();
    vi.advanceTimersByTime(500);
    expect(announceSpy).not.toHaveBeenCalled();

    // Retry succeeds — settles and announces.
    error = false;
    shown = 4;
    total = 4;
    flushSync();
    vi.advanceTimersByTime(250);
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('4 playlists matching "lofi".', {
      politeness: 'polite',
      channel: 'discover-search'
    });

    // User clears search; server reloads default list — announces once loading finishes.
    query = '';
    loading = true;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(1);

    shown = 20;
    total = 20;
    loading = false;
    flushSync();
    expect(announceSpy).toHaveBeenCalledTimes(2);
    expect(announceSpy).toHaveBeenLastCalledWith('Showing all 20 playlists.', {
      politeness: 'polite',
      channel: 'discover-search'
    });
    cleanup();
  });

  it('respects the enabled guard for inactive tabs or overlays', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let enabled = $state(false);
    let query = $state('');
    let shown = $state(5);
    const total = $state(5);

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'spotify-playlists-search',
        query: () => query,
        shown: () => shown,
        total: () => total,
        singular: 'playlist',
        plural: 'playlists',
        enabled: () => enabled
      });
    });

    flushSync();
    query = 'chill';
    shown = 2;
    flushSync();
    vi.advanceTimersByTime(500);
    expect(announceSpy).not.toHaveBeenCalled();

    enabled = true;
    flushSync();
    vi.advanceTimersByTime(250);
    expect(announceSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenLastCalledWith('2 playlists matching "chill".', {
      politeness: 'polite',
      channel: 'spotify-playlists-search'
    });
    cleanup();
  });

  it('short-circuits without reading shown, total, query, singular, or plural while disabled, loading, or errored', () => {
    const announceSpy = vi.spyOn(liveAnnouncer, 'announce');
    let enabled = $state(false);
    let loading = $state(false);
    let error = $state(false);
    let query = $state('');
    let shown = $state(10);
    const total = $state(10);

    const querySpy = vi.fn(() => query);
    const shownSpy = vi.fn(() => shown);
    const totalSpy = vi.fn(() => total);
    const singularSpy = vi.fn(() => 'album');
    const pluralSpy = vi.fn(() => 'albums');

    const cleanup = $effect.root(() => {
      useSearchStatusAnnouncer({
        channel: 'library-albums-search',
        query: querySpy,
        shown: shownSpy,
        total: totalSpy,
        singular: singularSpy,
        plural: pluralSpy,
        loading: () => loading,
        error: () => error,
        enabled: () => enabled
      });
    });

    // Clear the single untrack() setup call to query() so we only count reactive effect reads.
    querySpy.mockClear();

    // 1. Disabled: effect returns before reading any count or label getters.
    flushSync();
    query = 'ambient';
    shown = 3;
    flushSync();
    expect(querySpy).not.toHaveBeenCalled();
    expect(shownSpy).not.toHaveBeenCalled();
    expect(totalSpy).not.toHaveBeenCalled();
    expect(singularSpy).not.toHaveBeenCalled();
    expect(pluralSpy).not.toHaveBeenCalled();

    // 2. Enabled + loading: still returns before reading any count or label getters.
    loading = true;
    enabled = true;
    flushSync();
    expect(querySpy).not.toHaveBeenCalled();
    expect(shownSpy).not.toHaveBeenCalled();
    expect(totalSpy).not.toHaveBeenCalled();
    expect(singularSpy).not.toHaveBeenCalled();
    expect(pluralSpy).not.toHaveBeenCalled();

    // 3. Enabled + errored: still returns before reading any count or label getters.
    loading = false;
    error = true;
    flushSync();
    expect(querySpy).not.toHaveBeenCalled();
    expect(shownSpy).not.toHaveBeenCalled();
    expect(totalSpy).not.toHaveBeenCalled();
    expect(singularSpy).not.toHaveBeenCalled();
    expect(pluralSpy).not.toHaveBeenCalled();
    expect(announceSpy).not.toHaveBeenCalled();

    // 4. Guards clear: getters run and the settled query is announced.
    error = false;
    flushSync();
    expect(querySpy).toHaveBeenCalledTimes(1);
    expect(shownSpy).toHaveBeenCalledTimes(1);
    expect(totalSpy).toHaveBeenCalledTimes(1);
    expect(singularSpy).toHaveBeenCalledTimes(1);
    expect(pluralSpy).toHaveBeenCalledTimes(1);

    vi.advanceTimersByTime(250);
    expect(announceSpy).toHaveBeenCalledExactlyOnceWith('3 albums matching "ambient".', {
      politeness: 'polite',
      channel: 'library-albums-search'
    });

    cleanup();
  });
});

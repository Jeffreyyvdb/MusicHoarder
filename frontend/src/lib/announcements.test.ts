import { beforeEach, describe, expect, it } from 'vitest';
import {
  playlistCustomOrderAnnouncement,
  playlistImportPreviewAnnouncement,
  trackSortAnnouncement
} from '#lib/announcements.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

describe('announcements helpers', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  it('formats track sort and playlist custom order announcements', () => {
    expect(trackSortAnnouncement('Title', 'asc')).toBe('Sorted by Title, ascending');
    expect(trackSortAnnouncement('Date added', 'desc')).toBe('Sorted by Date added, descending');
    expect(playlistCustomOrderAnnouncement()).toBe('Sorted by Custom order');

    liveAnnouncer.announce(trackSortAnnouncement('Artist', 'asc'), {
      politeness: 'polite',
      channel: 'playlist-sort'
    });
    expect(liveAnnouncer.politeMessage).toBe('Sorted by Artist, ascending');

    liveAnnouncer.announce(playlistCustomOrderAnnouncement(), {
      politeness: 'polite',
      channel: 'playlist-sort'
    });
    expect(liveAnnouncer.politeMessage).toBe('Sorted by Custom order');
  });

  it('formats playlist import preview announcements for zero, singular, and plural matches', () => {
    expect(playlistImportPreviewAnnouncement(0, 0)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(0, 15)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(-1, 5)).toBe('No tracks matched your library');
    expect(playlistImportPreviewAnnouncement(1, 1)).toBe('1 of 1 track matched your library');
    expect(playlistImportPreviewAnnouncement(1, 15)).toBe('1 of 15 tracks matched your library');
    expect(playlistImportPreviewAnnouncement(12, 15)).toBe('12 of 15 tracks matched your library');
    expect(playlistImportPreviewAnnouncement(1200, 1500)).toBe(
      '1,200 of 1,500 tracks matched your library'
    );
    expect(playlistImportPreviewAnnouncement(5, 3)).toBe('5 of 5 tracks matched your library');

    liveAnnouncer.announce(playlistImportPreviewAnnouncement(12, 15), {
      politeness: 'polite',
      channel: 'playlist-import-status'
    });
    expect(liveAnnouncer.politeMessage).toBe('12 of 15 tracks matched your library');
  });
});

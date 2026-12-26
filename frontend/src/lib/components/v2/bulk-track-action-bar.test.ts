import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ApiSong } from '#lib/api/songs.ts';
import { createTrackListView } from '#lib/track-list-view.svelte.ts';
import { createTrackSelection, MAX_TRACK_SELECTION } from '#lib/track-selection.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({
  goto: vi.fn(),
  beforeNavigate: vi.fn(),
  afterNavigate: vi.fn()
}));
vi.mock('$app/state', () => ({ page: { url: new URL('http://localhost/library'), data: {} } }));

import BulkTrackActionBar from './BulkTrackActionBar.svelte';
import TrackList from '#lib/components/file-browser/TrackList.svelte';

function makeSong(id: number): ApiSong {
  return {
    id,
    title: `Track ${id}`,
    artist: 'Artist',
    album: 'Album',
    fileName: `Track ${id}.flac`,
    durationSeconds: 180
  } as ApiSong;
}

describe('BulkTrackActionBar docked cap state', () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
  });

  it('renders docked in flow with explicit cap notice when selection is capped below totalCount', () => {
    const songs = Array.from({ length: 1500 }, (_, i) => makeSong(i + 1));
    const selection = createTrackSelection({ tracks: () => songs });
    selection.selectAll();

    const { body } = render(BulkTrackActionBar, {
      props: {
        selection,
        totalCount: songs.length
      }
    });

    const toolbarMatch = body.match(/<div\b[^>]*data-mh-bulk-action-bar[^>]*>/);
    expect(toolbarMatch).not.toBeNull();
    expect(toolbarMatch?.[0]).not.toContain('fixed ');
    expect(toolbarMatch?.[0]).toContain('shrink-0');
    expect(body).toContain('1,000 of 1,500 selected');
    expect(body).toContain('data-mh-selection-cap');
    expect(body).toContain(`${MAX_TRACK_SELECTION.toLocaleString()}-track batch limit`);
    expect(body).not.toContain('Select all');
    expect(body).toContain('Clear');
  });

  it('omits cap notice when totalCount does not exceed maxSelection', () => {
    const songs = Array.from({ length: MAX_TRACK_SELECTION }, (_, i) => makeSong(i + 1));
    const selection = createTrackSelection({ tracks: () => songs });
    selection.selectAll();

    const { body } = render(BulkTrackActionBar, {
      props: {
        selection,
        totalCount: songs.length
      }
    });

    expect(body).toContain('1,000 selected');
    expect(body).not.toContain('data-mh-selection-cap');
    expect(body).not.toContain('batch limit');
    expect(body).not.toContain('Select all');
    expect(body).toContain('Clear');
  });

  it('shows Select all when selection is partial and below the cap', () => {
    const songs = Array.from({ length: 1500 }, (_, i) => makeSong(i + 1));
    const selection = createTrackSelection({ tracks: () => songs });
    selection.toggle(1, 0);

    const { body } = render(BulkTrackActionBar, {
      props: {
        selection,
        totalCount: songs.length
      }
    });

    expect(body).toContain('1 selected');
    expect(body).not.toContain('data-mh-selection-cap');
    expect(body).toContain('Select all');
  });
});

describe('TrackList header checkbox cap state', () => {
  beforeEach(() => {
    vi.restoreAllMocks();
    vi.spyOn(liveAnnouncer, 'announce').mockImplementation(() => true);
  });

  it('renders header checkbox as indeterminate (aria-checked="mixed") when capped on >1,000 tracks', () => {
    const songs = Array.from({ length: 1500 }, (_, i) => makeSong(i + 1));
    const view = createTrackListView({
      songs: () => songs,
      searchQuery: () => '',
      chips: () => [],
      onChipsChange: () => {}
    });
    const selection = createTrackSelection({ tracks: () => view.sorted });
    selection.selectAll();

    const { body } = render(TrackList, {
      props: {
        view,
        playbackSource: { label: 'My tracks', href: '/library' },
        isLoading: false,
        selection,
        onSelect: () => {}
      }
    });

    const checkboxMatch = body.match(
      /<button\b[^>]*role="checkbox"[^>]*aria-label="Select all tracks"[^>]*>/
    );
    expect(checkboxMatch).not.toBeNull();
    expect(checkboxMatch?.[0]).toContain('aria-checked="mixed"');
    expect(body).toContain('data-mh-no-clearance');
  });

  it('renders header checkbox as checked (aria-checked="true") when all tracks of a <=1,000 list are selected', () => {
    const songs = Array.from({ length: 5 }, (_, i) => makeSong(i + 1));
    const view = createTrackListView({
      songs: () => songs,
      searchQuery: () => '',
      chips: () => [],
      onChipsChange: () => {}
    });
    const selection = createTrackSelection({ tracks: () => view.sorted });
    selection.selectAll();

    const { body } = render(TrackList, {
      props: {
        view,
        playbackSource: { label: 'My tracks', href: '/library' },
        isLoading: false,
        selection,
        onSelect: () => {}
      }
    });

    const checkboxMatch = body.match(
      /<button\b[^>]*role="checkbox"[^>]*aria-label="Select all tracks"[^>]*>/
    );
    expect(checkboxMatch).not.toBeNull();
    expect(checkboxMatch?.[0]).toContain('aria-checked="true"');
  });
});

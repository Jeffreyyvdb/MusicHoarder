import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong, ArtistDiscography, ArtistRelease } from '#lib/api-client.ts';
import { ArtistPageState } from '#lib/stores/artist-page.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
import { createTrackListView, type SortKey } from '#lib/track-list-view.svelte.ts';
import { createTrackSelection } from '#lib/track-selection.svelte.ts';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/library'),
    data: { user: { id: 'u1', role: 'Admin', email: 'admin@example.com' } }
  }
}));

vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));

const { default: TrackList } = await import('./file-browser/TrackList.svelte');
const { default: ArtistDiscographyV2 } = await import('./v2/ArtistDiscographyV2.svelte');

function makeSong(id: number): ApiSong {
  return {
    id,
    fileName: `track-${id}.flac`,
    title: `Track ${id}`,
    artist: 'Artist',
    album: 'Album',
    durationSeconds: 180 + id,
    fileSizeBytes: 1000
  } as ApiSong;
}

function makeRelease(index: number): ArtistRelease {
  return {
    key: `album:release-${index}`,
    kind: 'album',
    title: `Release ${index}`,
    releaseDate: '2024-01-01',
    coverUrl: null,
    explicit: false,
    editionIds: [`ed-${index}`],
    upcoming: false,
    ownedTracks: 0,
    totalTracks: 10,
    libraryAlbum: null,
    queuedTracks: 0,
    downloadedTracks: 0,
    failedTracks: 0
  };
}

function makeArtistPage(releaseCount: number): ArtistPageState {
  const state = new ArtistPageState();
  const data: ArtistDiscography = {
    artist: 'Test Artist',
    catalog: {
      status: 'linked',
      deezerArtistId: '123',
      name: 'Test Artist',
      pictureUrl: null,
      fans: 1000
    },
    candidates: [],
    follow: null,
    releases: Array.from({ length: releaseCount }, (_, i) => makeRelease(i + 1)),
    releasesUnavailable: false,
    downloadsEnabled: false
  };
  state.artist = 'Test Artist';
  state.data = data;
  return state;
}

function renderTrackList(
  sortKey: SortKey,
  sortDir?: 'asc' | 'desc',
  selectionMode?: 'on' | 'off'
): string {
  const songs = [makeSong(1), makeSong(2)];
  const selection = selectionMode ? createTrackSelection({ tracks: () => songs }) : undefined;
  if (selectionMode === 'on') selection?.enterMode();
  const view = createTrackListView({
    songs: () => songs,
    searchQuery: () => '',
    initialSortKey: sortKey
  });
  if (sortDir) view.setSortDir(sortDir);

  const { body } = render(TrackList, {
    props: {
      view,
      playbackSource: { label: 'Library', href: '/library' },
      isLoading: false,
      onSelect: () => {},
      selection
    }
  });
  return body;
}

function extractTracksHead(html: string): string {
  const start = html.indexOf('data-mh-tracks-head');
  expect(start).toBeGreaterThan(-1);
  const end = html.indexOf('data-mh-tracks=', start);
  expect(end).toBeGreaterThan(start);
  return html.slice(start, end);
}

describe('TrackList desktop accessibility state', () => {
  beforeEach(() => {
    liveAnnouncer.reset();
  });

  it('shows the checkbox column only in selection mode', () => {
    expect(renderTrackList('title', 'asc', 'off')).not.toContain('role="checkbox"');
    // The header's and one per row.
    expect(renderTrackList('title', 'asc', 'on').match(/role="checkbox"/g)).toHaveLength(3);
  });

  it('disables both the desktop library row and play glyph for a track still downloading', async () => {
    const { offlineStore } = await import('#lib/stores/offline.svelte.ts');
    const { parseDownloads } = await import('#lib/native/downloads.ts');
    offlineStore.updateReady(
      parseDownloads({
        songs: [
          { id: 1, state: 'waiting' },
          { id: 2, state: 'ready' }
        ]
      })
    );
    offlineStore.disconnect(true);
    try {
      const body = renderTrackList('title', 'asc');
      const rows = body.match(/<button[^>]*data-row-main[^>]*>/g) ?? [];
      const play = body.match(/<button[^>]*aria-label="Play track"[^>]*>/g) ?? [];
      for (const buttons of [rows, play]) {
        expect(buttons).toHaveLength(2);
        expect(buttons[0]).toContain('disabled');
        expect(buttons[1]).not.toContain('disabled');
      }
    } finally {
      offlineStore.disconnect(false);
    }
  });

  it('exposes aria-pressed="true" and sr-only direction text on active text column headers', () => {
    const ascHead = extractTracksHead(renderTrackList('title', 'asc'));
    expect(ascHead.match(/aria-pressed="true"/g) ?? []).toHaveLength(1);
    expect(ascHead.match(/aria-pressed="false"/g) ?? []).toHaveLength(3);
    expect(ascHead).toContain('<span class="sr-only">, sorted ascending</span>');
    expect(ascHead).not.toContain(', sorted descending');
    expect(ascHead).toContain('aria-label="Sort by duration"');

    const descHead = extractTracksHead(renderTrackList('title', 'desc'));
    expect(descHead.match(/aria-pressed="true"/g) ?? []).toHaveLength(1);
    expect(descHead.match(/aria-pressed="false"/g) ?? []).toHaveLength(3);
    expect(descHead).toContain('<span class="sr-only">, sorted descending</span>');
    expect(descHead).not.toContain(', sorted ascending');
  });

  it('has the Rating column and its stars only while star ratings are turned on', () => {
    const off = renderTrackList('title', 'asc');
    expect(extractTracksHead(off)).not.toContain('Rating');
    expect(off).not.toContain('Rate ');

    ratingPrefs.setEnabled(true);
    try {
      const on = renderTrackList('title', 'asc');
      expect(extractTracksHead(on)).toContain('Rating');
      expect(on).toContain('Rate ');
    } finally {
      ratingPrefs.setEnabled(false);
    }
  });

  it('updates aria-pressed and dynamic aria-label on the duration sort button', () => {
    const ascHead = extractTracksHead(renderTrackList('dur', 'asc'));
    expect(ascHead.match(/aria-pressed="true"/g) ?? []).toHaveLength(1);
    expect(ascHead.match(/aria-pressed="false"/g) ?? []).toHaveLength(3);
    expect(ascHead).toContain('aria-label="Sort by duration, sorted ascending"');

    const descHead = extractTracksHead(renderTrackList('dur', 'desc'));
    expect(descHead.match(/aria-pressed="true"/g) ?? []).toHaveLength(1);
    expect(descHead.match(/aria-pressed="false"/g) ?? []).toHaveLength(3);
    expect(descHead).toContain('aria-label="Sort by duration, sorted descending"');
  });
});

describe('ArtistDiscographyV2 disclosure accessibility state', () => {
  it('links the desktop Show all toggle to #artist-discography-list with aria-expanded and aria-controls', () => {
    const { body } = render(ArtistDiscographyV2, {
      props: {
        state: makeArtistPage(15),
        hrefFor: () => null,
        compact: false
      }
    });

    expect(body).toContain('<ul id="artist-discography-list"');
    expect(body).toMatch(
      /<button[^>]*aria-expanded="false"[^>]*aria-controls="artist-discography-list"[^>]*>\s*Show all 15\s*<\/button>/
    );
  });

  it('keeps id="artist-discography-list" on the desktop list and omits the toggle when 12 or fewer releases are shown', () => {
    const { body } = render(ArtistDiscographyV2, {
      props: {
        state: makeArtistPage(12),
        hrefFor: () => null,
        compact: false
      }
    });

    expect(body).toContain('<ul id="artist-discography-list"');
    expect(body).not.toContain('aria-controls="artist-discography-list"');
    expect(body).not.toContain('aria-expanded=');
  });
});

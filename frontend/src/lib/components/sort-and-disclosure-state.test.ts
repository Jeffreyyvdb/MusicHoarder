import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { trackSortAnnouncement } from '#lib/announcements.ts';
import type { ApiSong, ArtistDiscography, ArtistRelease } from '#lib/api-client.ts';
import { ArtistPageState } from '#lib/stores/artist-page.svelte.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
import { createTrackListView, type SortKey } from '#lib/track-list-view.svelte.ts';

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('$app/env/public', () => ({
  PUBLIC_LOOPING_URL: ''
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

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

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

function renderTrackList(sortKey: SortKey, sortDir?: 'asc' | 'desc'): string {
  const songs = [makeSong(1), makeSong(2)];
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
      onSelect: () => {}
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

  it.each<SortKey>(['added', 'liked', 'spotify'])(
    'sets aria-pressed="false" on all four column buttons and omits direction text for non-column sort key "%s"',
    (sortKey) => {
      const head = extractTracksHead(renderTrackList(sortKey));
      const pressedFalse = head.match(/aria-pressed="false"/g) ?? [];
      expect(pressedFalse).toHaveLength(4);
      expect(head).not.toContain('aria-pressed="true"');
      expect(head).not.toContain(', sorted ascending');
      expect(head).not.toContain(', sorted descending');
      expect(head).toContain('aria-label="Sort by duration"');
      expect(head).not.toContain('aria-sort=');
    }
  );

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

  it('marks decorative sort icons aria-hidden="true", omits aria-sort on buttons, and announces sort changes via liveAnnouncer', () => {
    const source = readSrc('lib/components/file-browser/TrackList.svelte');
    expect(source).not.toContain('aria-sort');

    const handleSortIdx = source.indexOf('function handleSort');
    expect(handleSortIdx).toBeGreaterThan(-1);
    const toggleIdx = source.indexOf('view.toggleSort(k)', handleSortIdx);
    const announceIdx = source.indexOf('liveAnnouncer.announce(', handleSortIdx);
    expect(toggleIdx).toBeGreaterThan(handleSortIdx);
    expect(announceIdx).toBeGreaterThan(toggleIdx);

    const sortHeadStart = source.indexOf('{#snippet sortHead(');
    const sortHeadEnd = source.indexOf('{/snippet}', sortHeadStart);
    const sortHeadSrc = source.slice(sortHeadStart, sortHeadEnd);
    expect(sortHeadSrc).toContain('aria-pressed={view.sortKey === k}');
    expect(sortHeadSrc).toMatch(/<ArrowUp[\s\S]*?aria-hidden="true"/);
    expect(sortHeadSrc).toMatch(/<ArrowDown[\s\S]*?aria-hidden="true"/);

    const durBtnStart = source.indexOf("handleSort('dur', 'Duration')");
    const durBtnEnd = source.indexOf('</button>', durBtnStart);
    const durBtnSrc = source.slice(durBtnStart, durBtnEnd);
    expect(durBtnSrc).toMatch(/<ArrowUp[\s\S]*?aria-hidden="true"/);
    expect(durBtnSrc).toMatch(/<ArrowDown[\s\S]*?aria-hidden="true"/);
    expect(durBtnSrc).toMatch(/<Clock[\s\S]*?aria-hidden="true"/);
  });

  it('formats track sort announcements for polite live-region speech', () => {
    expect(trackSortAnnouncement('Title', 'asc')).toBe('Sorted by Title, ascending');
    expect(trackSortAnnouncement('Title', 'desc')).toBe('Sorted by Title, descending');
    expect(trackSortAnnouncement('Duration', 'asc')).toBe('Sorted by Duration, ascending');
    expect(trackSortAnnouncement('Duration', 'desc')).toBe('Sorted by Duration, descending');

    liveAnnouncer.announce(trackSortAnnouncement('Title', 'desc'));
    expect(liveAnnouncer.politeMessage).toBe('Sorted by Title, descending');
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

  it('keeps the mobile compact Show all button as a one-way action without aria-expanded', () => {
    const { body } = render(ArtistDiscographyV2, {
      props: {
        state: makeArtistPage(15),
        hrefFor: () => null,
        compact: true
      }
    });

    expect(body).toContain('Show all 15');
    expect(body).not.toContain('aria-expanded=');
    expect(body).not.toContain('aria-controls="artist-discography-list"');
  });

  it('binds aria-expanded={showAll} and aria-controls="artist-discography-list" on the desktop toggle in source', () => {
    const source = readSrc('lib/components/v2/ArtistDiscographyV2.svelte');
    expect(source).toContain('id="artist-discography-list"');
    expect(source).toContain('aria-expanded={showAll}');
    expect(source).toContain('aria-controls="artist-discography-list"');
  });
});

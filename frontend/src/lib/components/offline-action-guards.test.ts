import { render } from 'svelte/server';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { AlbumSummary, ApiSong, LibraryPlaylist } from '#lib/api-client.ts';
import type { RowAction } from '#lib/components/ui/row-action-menu/index.ts';
import { parseDownloads, type DownloadLibrary, type DownloadState } from '#lib/native/downloads.ts';
import type { AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
import type { SongVideo } from '#lib/components/file-browser/now-playing/song-video.svelte.ts';

const { mockSongsState, mockPlaylistsState, mockDownloadState, capturedRowGroups, dropdownState } =
  vi.hoisted(() => ({
    mockSongsState: {
      songs: [] as ApiSong[],
      songsById: new Map<number, ApiSong>(),
      albums: [] as AlbumSummary[],
      isLoading: false,
      hasLoaded: true,
      loaded: true,
      error: null as string | null,
      loadSongs: vi.fn(),
      revalidate: vi.fn(),
      startLive: vi.fn(),
      stopLive: vi.fn(),
      likedAtOf: vi.fn(() => null as string | null),
      toggleLike: vi.fn()
    },
    mockPlaylistsState: {
      playlists: [] as LibraryPlaylist[],
      byId: new Map<number, LibraryPlaylist>(),
      isLoading: false,
      hasLoaded: true,
      error: null as string | null,
      canExport: true,
      load: vi.fn(),
      revalidate: vi.fn(),
      create: vi.fn(),
      rename: vi.fn(),
      remove: vi.fn(),
      removeSong: vi.fn(),
      setExport: vi.fn(),
      reorder: vi.fn()
    },
    mockDownloadState: {
      available: true,
      library: {
        songs: new Map(),
        collections: [],
        bytes: 0,
        waitsForWifi: false
      } as DownloadLibrary
    },
    capturedRowGroups: { current: [] as RowAction[][] },
    dropdownState: { separatorCount: 0 }
  }));

type RenderChildren = (renderer: unknown) => void;

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/playlists/42'),
    data: {
      user: { id: 'u1', email: 'owner@example.com', role: 'Admin', isAdmin: true, capabilities: [] }
    }
  }
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get available() {
      return mockDownloadState.available;
    },
    get library() {
      return mockDownloadState.library;
    },
    get readySongIds() {
      return [...mockDownloadState.library.songs]
        .filter(([, s]) => s.state === 'ready')
        .map(([id]) => id);
    },
    stateOf(songId: number): DownloadState | null {
      return mockDownloadState.library.songs.get(songId)?.state ?? null;
    },
    statusOf: () => ({ kind: 'none' as const, done: 0, total: 0, failed: 0 }),
    sizeOf: () => 12_000_000,
    keepSong: vi.fn(),
    removeSong: vi.fn()
  }
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: mockSongsState
}));
vi.mock('#lib/stores/playlists.svelte.ts', () => ({
  playlistsStore: mockPlaylistsState,
  playlistSongs: (
    playlist: Pick<LibraryPlaylist, 'songIds'>,
    songsById: ReadonlyMap<number, ApiSong>
  ) => {
    const out: ApiSong[] = [];
    for (const songId of playlist.songIds) {
      const song = songsById.get(songId);
      if (song) out.push(song);
    }
    return out;
  }
}));
vi.mock('#lib/components/ui/row-action-menu/index.ts', () => ({
  RowActionMenuShell: (_renderer: unknown, props?: { groups?: RowAction[][] }) => {
    capturedRowGroups.current = props?.groups ?? [];
  }
}));
vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => {
  const PassThrough = (
    renderer: unknown,
    props?: {
      children?: RenderChildren;
      child?: (renderer: unknown, arg: { props: Record<string, unknown> }) => void;
    }
  ) => {
    props?.children?.(renderer);
    props?.child?.(renderer, { props: {} });
  };
  return {
    Root: PassThrough,
    Trigger: PassThrough,
    Content: PassThrough,
    Group: PassThrough,
    GroupHeading: PassThrough,
    Item: PassThrough,
    CheckboxItem: PassThrough,
    RadioGroup: PassThrough,
    RadioItem: PassThrough,
    Label: PassThrough,
    Sub: PassThrough,
    SubTrigger: PassThrough,
    SubContent: PassThrough,
    Separator: () => {
      dropdownState.separatorCount += 1;
    }
  };
});

import { offlineStore } from '#lib/stores/offline.svelte.ts';
import TrackRowMenu from '#lib/components/v2/TrackRowMenu.svelte';
import NowPlayingMoreMenu from '#lib/components/file-browser/now-playing/NowPlayingMoreMenu.svelte';
import TrackPanel from '#lib/components/file-browser/TrackPanel.svelte';
import PlaylistsV2 from '#lib/components/v2/PlaylistsV2.svelte';
import PlaylistDetailV2 from '#lib/components/v2/PlaylistDetailV2.svelte';

function makeSong(id: number, title = 'Midnight Echoes'): ApiSong {
  return {
    id,
    sourcePath: `The Static Waves/Echoes/0${id} ${title}.flac`,
    fileName: `0${id} ${title}.flac`,
    title,
    artist: 'The Static Waves',
    albumArtist: 'The Static Waves',
    album: 'Echoes',
    extension: '.flac',
    bitRate: 1411,
    durationSeconds: 240,
    fileSizeBytes: 12_000_000,
    originKind: 'Downloaded',
    isBuilt: true
  } as unknown as ApiSong;
}

function makeAlbum(song: ApiSong): AlbumSummary {
  return {
    key: 'the-static-waves::echoes',
    title: 'Echoes',
    artist: 'The Static Waves',
    coverUrl: null,
    songs: [song]
  } as unknown as AlbumSummary;
}

function makePlaylist(id: number, songIds: number[]): LibraryPlaylist {
  return {
    id,
    name: 'Road Trip',
    songIds,
    addedSongIds: songIds,
    missingCount: 0,
    source: null,
    exportToLibrary: false,
    createdAtUtc: '2026-12-01T00:00:00Z',
    updatedAtUtc: '2026-12-01T00:00:00Z'
  } as unknown as LibraryPlaylist;
}

function makeLyricsDoc(overrides: Partial<LyricsDoc> = {}): LyricsDoc {
  return {
    hasAny: false,
    hasSynced: false,
    canToggleSynced: false,
    showSynced: false,
    sourceLabel: 'LRCLIB',
    status: 'NotFound',
    origin: 'Lrclib',
    geniusSongId: null,
    verifyState: 'idle',
    recheckState: 'idle',
    synced: null,
    setShowSynced: vi.fn(),
    recheck: vi.fn(),
    verifyTiming: vi.fn(),
    syncToSong: vi.fn(),
    ensureLoaded: vi.fn(),
    ...overrides
  } as unknown as LyricsDoc;
}

function makeAiLyrics(overrides: Partial<AiLyrics> = {}): AiLyrics {
  return {
    hasTranslation: false,
    comparing: false,
    lyricsView: 'original',
    preferredSource: 'lrclib',
    preferSaving: false,
    canCompare: true,
    canEnhance: true,
    enhanceBusy: false,
    enhanceLabel: 'Improve with AI',
    confirmedInstrumental: false,
    isInstrumental: false,
    setLyricsView: vi.fn(),
    setPreferred: vi.fn(),
    ...overrides
  } as unknown as AiLyrics;
}

function makeVideo(overrides: Partial<SongVideo> = {}): SongVideo {
  return {
    playable: false,
    settled: true,
    songId: 1,
    info: null,
    infoUnavailable: false,
    localStream: null,
    offsetMs: 0,
    generation: 0,
    fetch: vi.fn(),
    ...overrides
  } as unknown as SongVideo;
}

beforeEach(() => {
  offlineStore.disconnect(false);
  offlineStore.updateReady(parseDownloads({ songs: [] }));
  mockDownloadState.available = true;
  mockDownloadState.library = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
  capturedRowGroups.current = [];
  dropdownState.separatorCount = 0;
  mockSongsState.songs = [];
  mockSongsState.songsById = new Map();
  mockSongsState.albums = [];
  mockSongsState.likedAtOf.mockReturnValue(null);
  mockPlaylistsState.playlists = [];
  mockPlaylistsState.byId = new Map();
  mockPlaylistsState.error = null;
  mockPlaylistsState.isLoading = false;
  mockPlaylistsState.hasLoaded = true;
});

afterEach(() => {
  offlineStore.disconnect(false);
  offlineStore.updateReady(parseDownloads({ songs: [] }));
});

describe('offlineStore.canMutate', () => {
  it('mirrors !offlineStore.active and restores immediately when back online', () => {
    expect(offlineStore.active).toBe(false);
    expect(offlineStore.canMutate).toBe(true);

    offlineStore.disconnect(true);
    expect(offlineStore.active).toBe(true);
    expect(offlineStore.canMutate).toBe(false);

    offlineStore.disconnect(false);
    expect(offlineStore.active).toBe(false);
    expect(offlineStore.canMutate).toBe(true);
  });
});

describe('TrackRowMenu offline guard', () => {
  it('hides server-only actions offline while keeping playback, navigation, Song info, and Remove download', () => {
    const song = makeSong(1);
    const downloads = parseDownloads({ songs: [{ id: 1, state: 'ready' }] });
    mockDownloadState.library = downloads;
    offlineStore.updateReady(downloads);
    offlineStore.disconnect(true);

    void render(TrackRowMenu, {
      props: { song, onplay: vi.fn(), onremove: vi.fn() }
    }).body;

    const offlineLabels = capturedRowGroups.current.flat().map((a) => a.label);
    expect(offlineLabels).toEqual([
      'Play',
      'Play next',
      'Add to queue',
      'Go to album',
      'Go to artist',
      'Song info',
      'Remove download'
    ]);
    for (const hidden of [
      'Add to favourites',
      'Remove from favourites',
      'Add to playlist…',
      'Download',
      'Share…',
      'Remove from playlist',
      'Report wrong download…'
    ]) {
      expect(offlineLabels).not.toContain(hidden);
    }

    // Restores immediately when back online.
    offlineStore.disconnect(false);
    void render(TrackRowMenu, {
      props: { song, onplay: vi.fn(), onremove: vi.fn() }
    }).body;
    const onlineLabels = capturedRowGroups.current.flat().map((a) => a.label);
    expect(onlineLabels).toContain('Add to favourites');
    expect(onlineLabels).toContain('Add to playlist…');
    expect(onlineLabels).toContain('Share…');
    expect(onlineLabels).toContain('Remove from playlist');
    expect(onlineLabels).toContain('Report wrong download…');
  });
});

describe('NowPlayingMoreMenu offline guard', () => {
  it('hides all server-only items and empty separators offline when lyrics and video are uncached', () => {
    const song = makeSong(1);
    const props = {
      song,
      isOwner: true,
      isCurrent: true,
      ai: makeAiLyrics(),
      viewerDoc: makeLyricsDoc(),
      lrclibDoc: makeLyricsDoc({ hasSynced: true }),
      video: makeVideo({ playable: false }),
      lrclibUrl: 'https://lrclib.net/track/1',
      albumHref: '/library?album=echoes',
      artistHref: '/library?artist=waves',
      onGo: vi.fn(),
      onShowLyrics: vi.fn(),
      onCompare: vi.fn(),
      onEnhance: vi.fn(),
      onManageVideo: vi.fn(),
      onAddToPlaylist: vi.fn(),
      onReport: vi.fn(),
      onHidePlayer: vi.fn()
    };

    offlineStore.disconnect(true);
    const offlineBody = render(NowPlayingMoreMenu, { props }).body;

    expect(offlineBody).toContain('Go to album');
    expect(offlineBody).toContain('Go to artist');
    expect(offlineBody).toContain('Playback speed');
    expect(offlineBody).toContain('Hide player');
    for (const hidden of [
      'Add to playlist…',
      'Share…',
      'Lyrics',
      'Music video',
      'Compare versions…',
      'Improve with AI…',
      'Check timing',
      'Look for synced lyrics',
      'Search for lyrics again',
      'View on LRCLIB',
      'Manage video…',
      'Report wrong download…'
    ]) {
      expect(offlineBody).not.toContain(hidden);
    }
    // Only the one separator between Go to album/artist and Playback speed/Hide player.
    expect(dropdownState.separatorCount).toBe(1);

    // Restores online items immediately.
    dropdownState.separatorCount = 0;
    offlineStore.disconnect(false);
    const onlineBody = render(NowPlayingMoreMenu, { props }).body;
    expect(onlineBody).toContain('Add to playlist…');
    expect(onlineBody).toContain('Share…');
    expect(onlineBody).toContain('Compare versions…');
    expect(onlineBody).toContain('Improve with AI…');
    expect(onlineBody).toContain('Check timing');
    expect(onlineBody).toContain('View on LRCLIB');
    expect(onlineBody).toContain('Manage video…');
    expect(onlineBody).toContain('Report wrong download…');
  });

  it('keeps cached lyrics and playable video toggles active offline without server-only submenu actions', () => {
    const song = makeSong(1);
    offlineStore.disconnect(true);

    const { body } = render(NowPlayingMoreMenu, {
      props: {
        song,
        isOwner: true,
        isCurrent: true,
        ai: makeAiLyrics({ hasTranslation: true }),
        viewerDoc: makeLyricsDoc({ hasAny: true, hasSynced: true, canToggleSynced: true }),
        lrclibDoc: makeLyricsDoc({ hasAny: true, hasSynced: true }),
        video: makeVideo({ playable: true }),
        lrclibUrl: 'https://lrclib.net/track/1',
        albumHref: '/library?album=echoes',
        artistHref: '/library?artist=waves',
        onGo: vi.fn(),
        onShowLyrics: vi.fn(),
        onCompare: vi.fn(),
        onEnhance: vi.fn(),
        onManageVideo: vi.fn(),
        onAddToPlaylist: vi.fn(),
        onReport: vi.fn(),
        onHidePlayer: vi.fn()
      }
    });

    expect(body).toContain('Lyrics');
    expect(body).toContain('Synced');
    expect(body).toContain('Plain');
    expect(body).toContain('Music video');
    expect(body).toContain('Show as background');
    expect(body).not.toContain('Manage video…');
    expect(body).not.toContain('Compare versions…');
    expect(body).not.toContain('Improve with AI…');
    expect(body).not.toContain('Check timing');
    expect(body).not.toContain('View on LRCLIB');
  });
});

describe('TrackPanel offline guard', () => {
  it('disables FavouriteButton with Requires connection hint and blocks online media offers offline', () => {
    const song = makeSong(1);
    const album = makeAlbum(song);
    const props = {
      album,
      song,
      trackIndex: 0,
      video: makeVideo({ playable: false, settled: true, songId: song.id }),
      onClose: vi.fn()
    };

    offlineStore.disconnect(true);
    const offlineBody = render(TrackPanel, { props }).body;

    expect(offlineBody).toContain('aria-label="Favourite — Requires connection"');
    expect(offlineBody).toContain('title="Requires connection"');
    expect(offlineBody).toContain('Favourites require a connection');
    expect(offlineBody).toMatch(
      /<button\b[^>]*disabled[^>]*aria-label="Favourite — Requires connection"|<button\b[^>]*aria-label="Favourite — Requires connection"[^>]*disabled/
    );
    expect(offlineBody).toContain('aria-label="Lyrics — unavailable offline"');
    expect(offlineBody).toContain('aria-label="Video — unavailable offline"');
    expect(offlineBody).not.toContain('No lyrics for this song');

    offlineStore.disconnect(false);
    const onlineBody = render(TrackPanel, { props }).body;
    expect(onlineBody).toContain('aria-label="Favourite"');
    expect(onlineBody).not.toContain('Favourites require a connection');
    expect(onlineBody).not.toContain('aria-label="Favourite — Requires connection"');
  });
});

describe('PlaylistsV2 offline guard', () => {
  it('disables Import M3U and New playlist in both toolbar and empty state offline with Requires connection hints', () => {
    mockPlaylistsState.playlists = [];
    offlineStore.disconnect(true);

    const offlineBody = render(PlaylistsV2).body;
    expect(offlineBody).toMatch(
      /<button\b[^>]*aria-label="Import M3U — Requires connection"[^>]*title="Requires connection"[^>]*disabled|<button\b[^>]*disabled[^>]*aria-label="Import M3U — Requires connection"[^>]*title="Requires connection"/
    );
    expect(offlineBody).toMatch(
      /<button\b[^>]*aria-label="New playlist — Requires connection"[^>]*title="Requires connection"[^>]*disabled|<button\b[^>]*disabled[^>]*aria-label="New playlist — Requires connection"[^>]*title="Requires connection"/
    );
    expect(offlineBody).toContain('aria-label="New Playlist — Requires connection"');
    expect(offlineBody).toContain('Creating or importing playlists requires a connection.');

    offlineStore.disconnect(false);
    const onlineBody = render(PlaylistsV2).body;
    expect(onlineBody).toContain('aria-label="Import M3U"');
    expect(onlineBody).toContain('aria-label="New playlist"');
    expect(onlineBody).not.toContain('Requires connection');
  });
});

describe('PlaylistDetailV2 offline guard', () => {
  it('disables Add tracks, hides drag handles and overflow menu, omits onremove, and keeps downloaded playback active offline', () => {
    const songs = [makeSong(1, 'Nightcall'), makeSong(2, 'Midnight City')];
    const playlist = makePlaylist(42, [1, 2]);
    mockSongsState.songs = songs;
    mockSongsState.songsById = new Map(songs.map((s) => [s.id, s]));
    mockPlaylistsState.byId = new Map([[42, playlist]]);

    const downloads = parseDownloads({ songs: [{ id: 2, state: 'ready' }] });
    mockDownloadState.library = downloads;
    offlineStore.updateReady(downloads);
    offlineStore.disconnect(true);

    const offlineBody = render(PlaylistDetailV2, { props: { id: 42 } }).body;

    expect(offlineBody).toContain('aria-label="Add tracks — Requires connection"');
    expect(offlineBody).toContain('title="Requires connection"');
    expect(offlineBody).not.toContain('data-playlist-handle=');
    expect(offlineBody).not.toContain('data-playlist-reorder-paused');
    expect(offlineBody).not.toContain('aria-label="More"');

    // Last rendered TrackRowMenu is for song 2 (downloaded): playable, no Remove from playlist.
    const row2Labels = capturedRowGroups.current.flat().map((a) => a.label);
    expect(row2Labels).toContain('Play');
    expect(row2Labels).not.toContain('Remove from playlist');

    // Restores online immediately.
    offlineStore.disconnect(false);
    const onlineBody = render(PlaylistDetailV2, { props: { id: 42 } }).body;
    expect(onlineBody).toContain('aria-label="Add tracks"');
    expect(onlineBody).toContain('data-playlist-handle="0"');
    expect(onlineBody).toContain('aria-label="More"');
    expect(capturedRowGroups.current.flat().map((a) => a.label)).toContain('Remove from playlist');
  });
});

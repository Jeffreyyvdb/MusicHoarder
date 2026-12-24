import { describe, expect, it } from 'vitest';
import type { AlbumSummary, ApiSong, GroupSummary, LibraryPlaylist } from '#lib/api-client.ts';
import type { LibraryCollectionItem, LibraryPinnedItem } from '#lib/library-feed.ts';
import {
  hasPlayableLibraryTracks,
  resolveLibraryPlayback,
  shuffleScopeForLibraryItem,
  type LibraryPlaybackContext
} from '#lib/library-playback.ts';
import { shuffleScopes } from '#lib/shuffle-prefs.ts';

function song(overrides: Partial<ApiSong> & { id: number }): ApiSong {
  return {
    sourcePath: `/music/source/${overrides.id}.flac`,
    destinationPath: `/music/library/${overrides.id}.flac`,
    isBuilt: true,
    fileName: `${overrides.id}.flac`,
    fileSizeBytes: 10_000_000,
    artist: 'Daft Punk',
    albumArtist: 'Daft Punk',
    album: 'Discovery',
    title: `Track ${overrides.id}`,
    enrichmentStatus: 'Enriched',
    originKind: 'Downloaded',
    originSource: 'DirectUrl',
    ...overrides
  };
}

function album(
  overrides: Partial<AlbumSummary> & { key: string; title: string; artist: string }
): AlbumSummary {
  const songs = overrides.songs ?? [];
  return {
    folderKeys: [overrides.key],
    nameKey: `${overrides.artist.toLowerCase()}::${overrides.title.toLowerCase()}`,
    year: 2001,
    trackCount: songs.length,
    durationSeconds: songs.length * 200,
    byteSize: songs.length * 10_000_000,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: songs[0]?.id ?? null,
    addedAtUtc: '2026-01-10T00:00:00Z',
    playCount: 0,
    trackIds: songs.map((s) => s.id),
    coverUrl: null,
    songs,
    ...overrides
  };
}

function artist(overrides: Partial<GroupSummary> & { key: string; label: string }): GroupSummary {
  return {
    albumCount: 1,
    trackCount: 2,
    durationSeconds: 400,
    byteSize: 20_000_000,
    coverArtist: overrides.label,
    coverTitle: 'Discovery',
    coverUrl: null,
    ...overrides
  };
}

function playlist(
  overrides: Partial<LibraryPlaylist> & { id: number; name: string }
): LibraryPlaylist {
  return {
    source: null,
    songIds: [],
    addedSongIds: [],
    missingCount: 0,
    exportToLibrary: false,
    createdAtUtc: '2026-01-01T00:00:00Z',
    updatedAtUtc: '2026-01-05T00:00:00Z',
    ...overrides
  };
}

function contextFor(
  songs: ApiSong[],
  opts?: { likedAtOf?: LibraryPlaybackContext['likedAtOf'] }
): LibraryPlaybackContext {
  return {
    trackListSongs: songs,
    songsById: new Map(songs.map((s) => [s.id, s])),
    builtSongs: songs.filter((s) => s.isBuilt),
    likedAtOf: opts?.likedAtOf ?? ((s) => s.likedAtUtc)
  };
}

describe('library-playback', () => {
  const likedSong = song({
    id: 1,
    title: 'One More Time',
    artist: 'Daft Punk',
    albumArtist: 'Daft Punk',
    likedAtUtc: '2026-02-01T12:00:00Z'
  });
  const localSong = song({
    id: 2,
    title: 'Local Demo',
    artist: 'Radiohead',
    albumArtist: 'Radiohead',
    originKind: 'Scanned',
    isBuilt: false,
    enrichmentStatus: 'NeedsReview'
  });
  const spotifySong = song({
    id: 3,
    title: 'Instant Crush',
    artist: 'Daft Punk, Julian Casablancas',
    artists: 'Daft Punk; Julian Casablancas',
    albumArtist: 'Daft Punk',
    originSource: 'SpotifyLiked',
    spotifyLikedAtUtc: '2026-02-02T12:00:00Z'
  });
  const collabSong = song({
    id: 4,
    title: 'Get Lucky',
    artist: 'Daft Punk feat. Pharrell Williams',
    albumArtist: 'Daft Punk'
  });
  const allSongs = [likedSong, localSong, spotifySong, collabSong];
  const ctx = contextFor(allSongs);

  it('resolves pinned-liked tracks with library shuffle scope and honors live likedAtOf overrides', () => {
    const item: LibraryPinnedItem = {
      kind: 'pinned-liked',
      id: 'pinned:liked',
      title: 'Liked Songs',
      subtitle: 'Playlist · 1 song',
      href: '/tracks?f=mh-liked',
      trackCount: 1,
      pinned: true,
      searchTerms: ['Liked Songs']
    };

    expect(shuffleScopeForLibraryItem(item)).toBe(shuffleScopes.library);
    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);

    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([1]);
    expect(resolved.shuffleScope).toBe(shuffleScopes.library);
    expect(resolved.source).toEqual({
      label: 'Liked Songs',
      href: '/tracks?f=mh-liked',
      shuffleScope: shuffleScopes.library
    });

    const withOverride = resolveLibraryPlayback(
      item,
      contextFor(allSongs, {
        likedAtOf: (s) => (s.id === 4 ? '2026-02-03T00:00:00Z' : null)
      })
    );
    expect(withOverride.songs.map((s) => s.id)).toEqual([4]);
  });

  it('resolves pinned-local tracks from scanned files with library shuffle scope', () => {
    const item: LibraryPinnedItem = {
      kind: 'pinned-local',
      id: 'pinned:local',
      title: 'Local Files',
      subtitle: 'Watched folder · 1 file',
      href: '/tracks?f=local',
      trackCount: 1,
      needsReviewCount: 1,
      pinned: true,
      searchTerms: ['Local Files']
    };

    expect(shuffleScopeForLibraryItem(item)).toBe(shuffleScopes.library);
    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);

    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([2]);
    expect(resolved.shuffleScope).toBe(shuffleScopes.library);
    expect(resolved.source).toEqual({
      label: 'Local Files',
      href: '/tracks?f=local',
      shuffleScope: shuffleScopes.library
    });
  });

  it('resolves playlist tracks in order via playlistSongs, skipping missing ids, with playlist scope', () => {
    const pl = playlist({ id: 42, name: 'Late Night Drive', songIds: [3, 999, 1] });
    const item: LibraryCollectionItem = {
      kind: 'playlist',
      id: 'playlist:42',
      title: pl.name,
      subtitle: 'Playlist · You',
      href: '/playlists/42',
      playlist: pl,
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: [pl.name]
    };

    expect(shuffleScopeForLibraryItem(item)).toBe(shuffleScopes.playlist(42));
    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);

    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([3, 1]);
    expect(resolved.shuffleScope).toBe('playlist:42');
    expect(resolved.source).toEqual({
      label: 'Late Night Drive',
      href: '/playlists/42',
      shuffleScope: 'playlist:42'
    });
  });

  it('resolves spotify-liked tracks with library shuffle scope', () => {
    const item: LibraryCollectionItem = {
      kind: 'spotify-liked',
      id: 'virtual:spotify-liked',
      title: 'Spotify Liked',
      subtitle: 'Playlist · Synced · 1 song',
      href: '/tracks?f=spotify-liked',
      trackCount: 1,
      isSynced: true,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Spotify Liked']
    };

    expect(shuffleScopeForLibraryItem(item)).toBe(shuffleScopes.library);
    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);

    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([3]);
    expect(resolved.shuffleScope).toBe(shuffleScopes.library);
    expect(resolved.source).toEqual({
      label: 'Spotify Liked',
      href: '/tracks?f=spotify-liked',
      shuffleScope: shuffleScopes.library
    });
  });

  it('resolves album tracks using album.artist fallback and album:<key> shuffle scope', () => {
    const trackNoArtist = song({ id: 5, artist: null, albumArtist: null, title: 'Aerodynamic' });
    const alb = album({
      key: 'daft-punk/discovery',
      title: 'Discovery',
      artist: 'Daft Punk',
      songs: [likedSong, trackNoArtist]
    });
    const item: LibraryCollectionItem = {
      kind: 'album',
      id: `album:${alb.key}`,
      title: alb.title,
      subtitle: `Album · ${alb.artist}`,
      href: `/library?album=${encodeURIComponent(alb.key)}`,
      album: alb,
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: [alb.title, alb.artist]
    };

    expect(shuffleScopeForLibraryItem(item)).toBe(shuffleScopes.album('daft-punk/discovery'));
    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);

    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([1, 5]);
    expect(resolved.songs[1].artist).toBe('Daft Punk');
    expect(resolved.shuffleScope).toBe('album:daft-punk/discovery');
    expect(resolved.source).toEqual({
      label: 'Discovery',
      href: '/library?album=daft-punk%2Fdiscovery',
      shuffleScope: 'album:daft-punk/discovery'
    });
  });

  it('resolves artist tracks from builtSongs matching lead and credited artists with library scope', () => {
    const daftItem: LibraryCollectionItem = {
      kind: 'artist',
      id: 'artist:Daft Punk',
      title: 'Daft Punk',
      subtitle: 'Artist · 1 album',
      href: '/library?artist=Daft%20Punk',
      artist: artist({ key: 'Daft Punk', label: 'Daft Punk', trackCount: 3 }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Daft Punk']
    };

    expect(shuffleScopeForLibraryItem(daftItem)).toBe(shuffleScopes.library);
    expect(hasPlayableLibraryTracks(daftItem, ctx)).toBe(true);

    const daftResolved = resolveLibraryPlayback(daftItem, ctx);
    expect(daftResolved.songs.map((s) => s.id)).toEqual([1, 3, 4]);
    expect(daftResolved.shuffleScope).toBe(shuffleScopes.library);
    expect(daftResolved.source).toEqual({
      label: 'Daft Punk',
      href: '/library?artist=Daft%20Punk',
      shuffleScope: shuffleScopes.library
    });

    const featuredItem: LibraryCollectionItem = {
      kind: 'artist',
      id: 'artist:Julian Casablancas',
      title: 'Julian Casablancas',
      subtitle: 'Artist · 1 album',
      href: '/library?artist=Julian%20Casablancas',
      artist: artist({ key: 'Julian Casablancas', label: 'Julian Casablancas', trackCount: 1 }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Julian Casablancas']
    };
    const featuredResolved = resolveLibraryPlayback(featuredItem, ctx);
    expect(featuredResolved.songs.map((s) => s.id)).toEqual([3]);
  });

  it('reports empty collections as non-playable and resolves empty song queues', () => {
    const emptyCtx = contextFor([]);

    const emptyLiked: LibraryPinnedItem = {
      kind: 'pinned-liked',
      id: 'pinned:liked',
      title: 'Liked Songs',
      subtitle: 'Playlist · 0 songs',
      href: '/tracks?f=mh-liked',
      trackCount: 0,
      pinned: true,
      searchTerms: ['Liked Songs']
    };
    const emptyLocal: LibraryPinnedItem = {
      kind: 'pinned-local',
      id: 'pinned:local',
      title: 'Local Files',
      subtitle: 'Watched folder · 0 files',
      href: '/tracks?f=local',
      trackCount: 0,
      needsReviewCount: 0,
      pinned: true,
      searchTerms: ['Local Files']
    };
    const emptyPlaylist: LibraryCollectionItem = {
      kind: 'playlist',
      id: 'playlist:7',
      title: 'Empty Mix',
      subtitle: 'Playlist · You',
      href: '/playlists/7',
      playlist: playlist({ id: 7, name: 'Empty Mix', songIds: [999] }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Empty Mix']
    };
    const emptySpotify: LibraryCollectionItem = {
      kind: 'spotify-liked',
      id: 'virtual:spotify-liked',
      title: 'Spotify Liked',
      subtitle: 'Playlist · Synced · 0 songs',
      href: '/tracks?f=spotify-liked',
      trackCount: 0,
      isSynced: true,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Spotify Liked']
    };
    const emptyAlbum: LibraryCollectionItem = {
      kind: 'album',
      id: 'album:empty',
      title: 'Empty Album',
      subtitle: 'Album · Nobody',
      href: '/library?album=empty',
      album: album({ key: 'empty', title: 'Empty Album', artist: 'Nobody', songs: [] }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Empty Album']
    };
    const emptyArtist: LibraryCollectionItem = {
      kind: 'artist',
      id: 'artist:Nobody',
      title: 'Nobody',
      subtitle: 'Artist · 0 albums',
      href: '/library?artist=Nobody',
      artist: artist({ key: 'Nobody', label: 'Nobody', trackCount: 0, albumCount: 0 }),
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Nobody']
    };

    for (const item of [
      emptyLiked,
      emptyLocal,
      emptyPlaylist,
      emptySpotify,
      emptyAlbum,
      emptyArtist
    ]) {
      expect(hasPlayableLibraryTracks(item, emptyCtx)).toBe(false);
      expect(resolveLibraryPlayback(item, emptyCtx).songs).toEqual([]);
    }
  });

  it('resolves downloaded-songs tracks with library shuffle scope', () => {
    const s1 = song({ id: 1, title: 'One', artist: 'Artist' });
    const s2 = song({ id: 2, title: 'Two', artist: 'Artist' });
    const item: LibraryCollectionItem = {
      kind: 'downloaded-songs',
      id: 'virtual:downloaded-songs',
      title: 'Downloaded Songs',
      subtitle: '2 individual songs',
      href: '/tracks?f=downloaded',
      trackCount: 2,
      songIds: [2, 1],
      isSynced: false,
      hasLocal: false,
      lastPlayedAtMs: 0,
      addedAtMs: 0,
      searchTerms: ['Downloaded Songs']
    };
    const ctx = {
      trackListSongs: [],
      songsById: new Map([
        [1, s1],
        [2, s2]
      ]),
      builtSongs: [s1, s2],
      likedAtOf: () => null
    };

    expect(hasPlayableLibraryTracks(item, ctx)).toBe(true);
    const resolved = resolveLibraryPlayback(item, ctx);
    expect(resolved.songs.map((s) => s.id)).toEqual([2, 1]);
    expect(resolved.source.href).toBe('/tracks?f=downloaded');
    expect(resolved.shuffleScope).toBe(shuffleScopes.library);
  });
});

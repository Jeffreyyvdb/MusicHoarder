import { redirect } from '@sveltejs/kit';
import type { AlbumSummaryDto, ApiSong, Grantor, LibraryPlaylist } from './api-client.ts';
import type { SessionUser } from './auth/session-types.ts';
import { downloadsPlugin, parseDownloads } from './native/downloads.ts';
import { appPathname } from './native/shell.ts';
import { PLAYBACK_QUEUE_KEY, PLAYBACK_SNAPSHOT_KEY } from './player-snapshot.ts';
import { downloadsStore } from './stores/downloads.svelte.ts';
import { offlineStore, type OfflinePreferences } from './stores/offline.svelte.ts';
import { playlistsStore } from './stores/playlists.svelte.ts';
import { songsStore } from './stores/songs.svelte.ts';

interface Snapshot {
  version: 1;
  user: SessionUser;
  preferences: OfflinePreferences;
  songs: ApiSong[];
  albums: AlbumSummaryDto[];
  details: AlbumSummaryDto[];
  grantors: Grantor[];
  playlists: LibraryPlaylist[];
  handoff?: { at: number; path: string; playback: string | null; queue: string | null };
}

function isSnapshot(value: unknown): value is Snapshot {
  if (!value || typeof value !== 'object') return false;
  const data = value as Partial<Snapshot>;
  return (
    data.version === 1 &&
    typeof data.user?.id === 'string' &&
    typeof data.preferences?.lyrics === 'boolean' &&
    typeof data.preferences.videos === 'boolean' &&
    Array.isArray(data.songs) &&
    Array.isArray(data.albums) &&
    Array.isArray(data.details) &&
    Array.isArray(data.grantors) &&
    Array.isArray(data.playlists)
  );
}

export function libraryJson(user: SessionUser, handoff = false): string {
  const { songs, albums, details, grantors, likeOverrides } = songsStore.snapshot;
  const data: Snapshot = {
    version: 1,
    user,
    preferences: offlineStore.preferences,
    albums,
    details,
    grantors,
    songs: songs.map((song) => {
      if (!song.plainLyrics && !song.syncedLyrics && !likeOverrides.has(song.id)) return song;
      return {
        ...song,
        plainLyrics: undefined,
        syncedLyrics: undefined,
        likedAtUtc: songsStore.likedAtOf(song)
      };
    }),
    playlists: playlistsStore.playlists
  };
  if (handoff) {
    data.handoff = {
      at: Date.now(),
      path: location.pathname + location.search,
      playback: null,
      queue: null
    };
    try {
      data.handoff.playback = sessionStorage.getItem(PLAYBACK_SNAPSHOT_KEY);
      data.handoff.queue = sessionStorage.getItem(PLAYBACK_QUEUE_KEY);
    } catch {
      // Private storage can be disabled. The library still opens without a resume position.
    }
  }
  return JSON.stringify(data);
}

async function restore() {
  const plugin = downloadsPlugin();
  if (!plugin) return null;
  const [saved, library] = await Promise.all([
    plugin.call('offlineLibrary'),
    plugin.call('library')
  ]);
  if (
    !saved ||
    typeof saved !== 'object' ||
    !('json' in saved) ||
    typeof saved.json !== 'string' ||
    !('owner' in saved) ||
    typeof saved.owner !== 'string' ||
    !library ||
    typeof library !== 'object' ||
    !('owner' in library) ||
    library.owner !== saved.owner ||
    !('songs' in library) ||
    !Array.isArray(library.songs)
  )
    return null;
  const data: unknown = JSON.parse(saved.json);
  if (!isSnapshot(data)) return null;
  const server = saved.owner.split('|')[0];
  if (
    !/^https?:\/\//.test(server) ||
    new URL(server).origin !== server ||
    saved.owner !== server + '|' + data.user.id
  )
    return null;

  const streams = new Map<number, string>();
  const covers = new Map<number, string>();
  const artworks = new Map<number, string>();
  const artworksByCover = new Map<string, string>();
  for (const song of library.songs) {
    if (song?.state !== 'ready' || typeof song.id !== 'number' || typeof song.url !== 'string')
      continue;
    if (new URL(song.url).origin !== server) continue;
    streams.set(song.id, song.url);
    const artwork =
      typeof song.artwork === 'string' && new URL(song.artwork).origin === server
        ? song.artwork
        : null;
    if (artwork) artworks.set(song.id, artwork);
    if (typeof song.cover === 'string') {
      covers.set(song.id, song.cover);
      if (artwork) artworksByCover.set(song.cover, artwork);
    }
  }
  const downloads = parseDownloads(library);
  offlineStore.enter({
    owner: saved.owner,
    server,
    streams,
    covers,
    artworks,
    artworksByCover,
    preferences: data.preferences
  });
  offlineStore.updateReady(downloads);
  downloadsStore.restoreOffline(data.user.id, downloads);
  songsStore.restoreOffline(data);
  playlistsStore.reset(data.playlists);
  // All servers share the local web view origin. Never inherit a previous server's player.
  const transfer = data.handoff;
  const recent = transfer && Date.now() - transfer.at < 30_000;
  try {
    sessionStorage.removeItem(PLAYBACK_QUEUE_KEY);
    sessionStorage.removeItem(PLAYBACK_SNAPSHOT_KEY);
    if (recent && transfer.queue && transfer.playback) {
      sessionStorage.setItem(PLAYBACK_QUEUE_KEY, transfer.queue);
      sessionStorage.setItem(PLAYBACK_SNAPSHOT_KEY, transfer.playback);
    }
  } catch {
    // Playback persistence is optional.
  }
  return { user: data.user, path: recent && appPathname(transfer.path) ? transfer.path : null };
}

let restored: ReturnType<typeof restore> | undefined;

/** Only the local build uses this load. The HTTPS build always goes through the server auth gate. */
export async function bootOffline() {
  const first = !restored;
  restored ??= restore().catch(() => null);
  const local = await restored;
  if (!local) {
    location.replace('/index.html#fallback');
    return new Promise<never>(() => {});
  }
  if (first && local.path && local.path !== '/overview') redirect(307, local.path);
  return { user: local.user, appVersion: null };
}

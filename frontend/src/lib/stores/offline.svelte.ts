import { downloadsPlugin, type DownloadLibrary } from '#lib/native/downloads.ts';
import { hasMethod, nativePlugin } from '#lib/native/shell.ts';

export type OfflinePreferences = { lyrics: boolean; videos: boolean };

type LocalSession = {
  owner: string;
  server: string;
  preferences: OfflinePreferences;
  streams: Map<number, string>;
  covers: Map<number, string>;
  artworks?: Map<number, string>;
  artworksByCover?: Map<string, string>;
};

let session = $state.raw<LocalSession | null>(null);
let ready = $state.raw<ReadonlySet<number>>(new Set());
let disconnected = $state(false);
let preferences = $state.raw<OfflinePreferences>({ lyrics: false, videos: false });

export const offlineStore = {
  get supported() {
    return hasMethod('Downloads', 'offlineLibrary');
  },
  get active() {
    return session !== null || disconnected;
  },
  get canMutate() {
    return !this.active;
  },
  get bundled() {
    return session !== null;
  },
  get preferences() {
    return preferences;
  },
  setPreferences(value: OfflinePreferences) {
    preferences = value;
  },
  disconnect(value: boolean) {
    disconnected = value;
  },
  enter(local: LocalSession) {
    preferences = local.preferences;
    session = local;
  },
  updateReady(library: DownloadLibrary) {
    ready = new Set(
      [...library.songs].filter(([, song]) => song.state === 'ready').map(([id]) => id)
    );
  },
  canPlay(id: number) {
    return !this.active || ready.has(id);
  },
  cover(id: number) {
    return session?.covers.get(id);
  },
  // The native player uses the precise download address as its key, including conversion parameters
  // and the original artwork URL indexed by DownloadCenter.localArt(for:).
  mediaAddress(url: string) {
    if (!session) return url;
    const byCover = session.artworksByCover?.get(url);
    if (byCover) return byCover;
    const path = new URL(url, session.server).pathname;
    const track = /^\/api\/mh\/songs\/(\d+)\/stream$/.exec(path);
    if (track) return session.streams.get(Number(track[1])) ?? '';
    const cover = /^\/api\/mh\/songs\/(\d+)\/cover$/.exec(path);
    if (cover) return session.artworks?.get(Number(cover[1])) ?? new URL(url, session.server).href;
    return new URL(url, session.server).href;
  },
  async media(id: number) {
    if (!session || !this.canPlay(id) || !hasMethod('Downloads', 'offlineMedia')) return null;
    const result = await downloadsPlugin()?.call('offlineMedia', { owner: session.owner, id });
    if (!result || typeof result !== 'object') return null;
    return {
      lyrics:
        preferences.lyrics && 'lyrics' in result && typeof result.lyrics === 'string'
          ? result.lyrics
          : null,
      video:
        preferences.videos && 'video' in result && typeof result.video === 'string'
          ? result.video
          : null,
      stream:
        preferences.videos && 'stream' in result && typeof result.stream === 'string'
          ? result.stream
          : null
    };
  },
  async reconnect() {
    if (!session || !hasMethod('ShellServer', 'checkServer')) return false;
    const answer = await nativePlugin('ShellServer')?.call('checkServer');
    if (!answer || typeof answer !== 'object' || !('status' in answer) || answer.status !== 'ok')
      return false;
    location.replace(session.server + location.pathname + location.search + '#mh-reconnected');
    return true;
  }
};

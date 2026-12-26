import {
  ApiError,
  type AddWishlistSourceResult,
  type DiscoverResolveResult,
  type ImportResolveResult,
  type ImportTrackPayload,
  type ImportTrackResult,
  type SettingsResponse
} from '#lib/api-client.ts';

export type ImportError = {
  kind: 'editorial' | 'generic';
  message: string;
  field: 'url' | 'title' | null;
};

export interface AddFromUrlControllerDeps {
  getUrl: () => string;
  setUrl: (value: string) => void;
  setResolving: (value: boolean) => void;
  getResolved: () => ImportResolveResult | null;
  setResolved: (value: ImportResolveResult | null) => void;
  getTitle: () => string;
  setTitle: (value: string) => void;
  getArtist: () => string;
  setArtist: (value: string) => void;
  getAlbum: () => string;
  setAlbum: (value: string) => void;
  setError: (value: ImportError | null) => void;
  setSubmitting: (value: boolean) => void;
  setDone: (value: string | null) => void;
  getDownloadVideo: () => boolean;
  setDownloadVideo: (value: boolean) => void;
  getPlaylist: () => DiscoverResolveResult | null;
  setPlaylist: (value: DiscoverResolveResult | null) => void;
  setSubscribing: (value: boolean) => void;
  getDownloadsEnabled: () => boolean | null;
  setDownloadsEnabled: (value: boolean | null) => void;
  isAdmin: () => boolean;
  onPlaylistSubscribed: (playlist: DiscoverResolveResult, result: AddWishlistSourceResult) => void;
  notifyWishlistActivity: () => void;
  resolveImportUrl: (url: string) => Promise<ImportResolveResult>;
  resolveDiscoverUrl: (url: string) => Promise<DiscoverResolveResult>;
  subscribeToResolvedPlaylist: (
    playlist: DiscoverResolveResult
  ) => Promise<AddWishlistSourceResult>;
  importTrack: (payload: ImportTrackPayload) => Promise<ImportTrackResult>;
  fetchSettings: () => Promise<Pick<SettingsResponse, 'downloads'>>;
}

export function toResolveError(err: unknown, fallback: string): ImportError {
  if (err instanceof ApiError && err.code === 'spotify_editorial_blocked') {
    return { kind: 'editorial', message: err.message, field: 'url' };
  }
  return {
    kind: 'generic',
    message: err instanceof Error ? err.message : fallback,
    field: 'url'
  };
}

/**
 * Monotonic request-sequence guard and settings-fetch coordinator for AddFromUrlDialog.
 *
 * The dialog stays mounted inside LazyOverlay for the entire session, so closing or starting a
 * newer action must invalidate any in-flight resolve/subscribe/import request before it can write
 * stale state or invoke a newer open's `onPlaylistSubscribed` callback. `fetchSettings()` stays
 * independent of `requestSeq` so a valid response arriving after close still caches
 * `downloadsEnabled`, while transient failures reset `settingsLoading` and retry on a future open.
 */
export function createAddFromUrlController(deps: AddFromUrlControllerDeps) {
  let requestSeq = 0;
  let settingsLoaded = false;
  let settingsLoading = false;

  function reset(): void {
    requestSeq += 1;
    deps.setUrl('');
    deps.setResolved(null);
    deps.setTitle('');
    deps.setArtist('');
    deps.setAlbum('');
    deps.setError(null);
    deps.setDone(null);
    deps.setResolving(false);
    deps.setSubmitting(false);
    deps.setPlaylist(null);
    deps.setSubscribing(false);
  }

  async function ensureSettingsLoaded(): Promise<void> {
    if (settingsLoaded || settingsLoading) return;
    settingsLoading = true;
    try {
      const settings = await deps.fetchSettings();
      deps.setDownloadsEnabled(settings.downloads.enabled && settings.downloads.autoDownload);
      settingsLoaded = true;
    } catch {
      // Non-fatal — fall back to wishlist wording and retry on a future open.
    } finally {
      settingsLoading = false;
    }
  }

  async function resolve(): Promise<void> {
    const u = deps.getUrl().trim();
    if (!u) return;
    const seq = ++requestSeq;
    deps.setResolving(true);
    deps.setSubmitting(false);
    deps.setSubscribing(false);
    deps.setError(null);
    deps.setResolved(null);
    deps.setPlaylist(null);
    deps.setDone(null);
    try {
      const r = await deps.resolveImportUrl(u);
      if (seq !== requestSeq) return;
      deps.setResolved(r);
      deps.setTitle(r.title);
      deps.setArtist(r.artist);
      // Pre-filled with the release the source knows, or (for a plain YouTube video) the single name
      // the track would be filed under — so the album folder is never a surprise "Unknown Album".
      deps.setAlbum(r.album ?? r.title);
      // A pasted YouTube link IS the video — default the clip download on there; Spotify
      // imports would fetch a video by search, so leave that an explicit opt-in.
      deps.setDownloadVideo(r.source === 'youtube');
    } catch (err) {
      if (seq !== requestSeq) return;
      if (err instanceof ApiError && err.code === 'playlist_link') {
        // Not one track: offer to keep the playlist in sync.
        try {
          const p = await deps.resolveDiscoverUrl(u);
          if (seq !== requestSeq) return;
          deps.setPlaylist(p);
        } catch (inner) {
          if (seq !== requestSeq) return;
          deps.setError(toResolveError(inner, 'Could not read that playlist.'));
        }
      } else {
        deps.setError(toResolveError(err, 'Could not resolve that link.'));
      }
    } finally {
      if (seq === requestSeq) {
        deps.setResolving(false);
      }
    }
  }

  async function subscribe(): Promise<void> {
    const p = deps.getPlaylist();
    if (!p || p.subscribed) return;
    const seq = ++requestSeq;
    deps.setSubscribing(true);
    deps.setError(null);
    try {
      const res = await deps.subscribeToResolvedPlaylist(p);
      deps.notifyWishlistActivity();
      if (seq !== requestSeq) return;
      deps.setPlaylist({ ...p, subscribed: true });
      deps.onPlaylistSubscribed(p, res);
      const downloadsEnabled = deps.getDownloadsEnabled();
      deps.setDone(
        p.provider === 'youtube'
          ? `Subscribed to “${p.title}”. Its videos go on your wishlist${
              downloadsEnabled ? ' and download automatically' : ' as they are read'
            }.`
          : `Subscribed to “${p.title}”. Its tracks go on your wishlist${
              downloadsEnabled ? ' and download automatically' : ' as they are read'
            }.`
      );
    } catch (err) {
      if (seq !== requestSeq) return;
      deps.setError({
        kind: 'generic',
        message: err instanceof Error ? err.message : 'Could not subscribe to the playlist.',
        field: null
      });
    } finally {
      if (seq === requestSeq) {
        deps.setSubscribing(false);
      }
    }
  }

  async function confirm(): Promise<void> {
    const r = deps.getResolved();
    if (!r) return;
    const trimmedTitle = deps.getTitle().trim();
    if (!trimmedTitle) {
      deps.setError({ kind: 'generic', message: 'A title is required.', field: 'title' });
      return;
    }
    const seq = ++requestSeq;
    deps.setSubmitting(true);
    deps.setError(null);
    try {
      const res = await deps.importTrack({
        source: r.source,
        title: trimmedTitle,
        artist: deps.getArtist().trim(),
        album: deps.getAlbum().trim() || undefined,
        durationMs: r.durationMs,
        coverUrl: r.coverUrl,
        spotifyTrackId: r.spotifyTrackId,
        isrc: r.isrc,
        sourceUrl: r.sourceUrl,
        downloadMusicVideo: deps.isAdmin() ? deps.getDownloadVideo() : false
      });
      deps.notifyWishlistActivity();
      if (seq !== requestSeq) return;
      deps.setDone(
        res.jobStarted
          ? 'Downloading now — it’ll appear in your library once processed.'
          : 'Queued — it’ll download on the next sweep.'
      );
      // Reset the preview so another link starts clean.
      deps.setResolved(null);
      deps.setUrl('');
      deps.setTitle('');
      deps.setArtist('');
      deps.setAlbum('');
    } catch (err) {
      if (seq !== requestSeq) return;
      deps.setError({
        kind: 'generic',
        message: err instanceof Error ? err.message : 'Could not queue the download.',
        field: null
      });
    } finally {
      if (seq === requestSeq) {
        deps.setSubmitting(false);
      }
    }
  }

  return { reset, ensureSettingsLoaded, resolve, subscribe, confirm };
}

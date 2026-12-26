import { offlineStore } from '#lib/stores/offline.svelte.ts';
import { untrack } from 'svelte';
import { poll as pollWhileVisible } from '#lib/poll.ts';
import {
  deleteSongVideo,
  fetchSongVideo,
  getSongVideoInfo,
  getSongVideoInfoUntilSettled,
  resetSongVideoOffset,
  setSongVideoOffset,
  type SongVideoInfo
} from '#lib/api-client.ts';

/** How often a server-side fetch is polled until it settles (they take ~30–60s). */
const POLL_MS = 3000;

/**
 * The music video attached to the song Now Playing shows: its status and sync offset, loaded
 * once and shared by everything that needs it — the backdrop behind the player, the Video mode,
 * the ⋯ menu's Music video section and the Manage video sheet. It used to be loaded twice (by the
 * panel and by the backdrop), and the admin actions lived in the backdrop's floating popover; one
 * owner means a nudge moves the backdrop and the watch view together, live.
 *
 * The owner (SongDetailHost) drives it from two effects:
 *   $effect(() => (id == null ? undefined : video.load(id)));
 *   $effect(() => (video.info?.status === 'Fetching' ? video.poll() : undefined));
 */
export class SongVideo {
  localStream = $state<string>();
  songId = $state<number | null>(null);
  info = $state<SongVideoInfo | null>(null);
  /** The first load has a definitive answer (a record, or none attached). */
  settled = $state(false);
  /** The info load keeps failing and is retrying in the background. Unknown is NOT "none". */
  infoUnavailable = $state(false);
  /** Local mirror of info.syncOffsetMs, moved optimistically by a nudge. */
  offsetMs = $state(0);
  /**
   * Bumped when a refetch settles: the backdrop and the watch view give the new file a clean
   * slate even when the old one had failed or ended.
   */
  generation = $state(0);
  busy = $state(false);
  /** Monotonic sequence counter for offset writes so stale responses never overwrite newer taps. */
  private offsetSeq = 0;
  /** The newest offset write the server has answered. */
  private confirmedSeq = 0;

  /** Ready and its file is actually on disk — fileMissing means the stream endpoint would 404. */
  get playable(): boolean {
    return this.info?.status === 'Ready' && !this.info.fileMissing;
  }

  /**
   * Load (and reload on song change) the video info. The load only settles on a definitive answer
   * (info, or a 404 meaning none attached) and retries everything else until aborted — a
   * transient failure after a page refresh must read as "unavailable", never as "no video, fetch
   * it again". Returns the abort, for the owner's effect cleanup.
   */
  load(id: number): () => void {
    untrack(() => {
      this.offsetSeq += 1;
      this.songId = id;
      this.localStream = undefined;
      this.info = null;
      this.settled = false;
      this.infoUnavailable = false;
      this.offsetMs = 0;
    });
    const abort = new AbortController();
    if (offlineStore.active) {
      void offlineStore
        .media(id)
        .then((media) => {
          if (abort.signal.aborted || !media?.stream || !media.video) return;
          const info: SongVideoInfo = JSON.parse(media.video);
          if (info.status !== 'Ready' || info.fileMissing) return;
          this.localStream = media.stream;
          this.info = info;
          this.offsetMs = info.syncOffsetMs;
        })
        .catch(() => {
          // An unreadable optional video leaves the track playable as audio.
        })
        .finally(() => {
          if (!abort.signal.aborted) this.settled = true;
        });
      return () => abort.abort();
    }
    getSongVideoInfoUntilSettled(id, {
      signal: abort.signal,
      onRetry: () => {
        if (!abort.signal.aborted) this.infoUnavailable = true;
      }
    }).then(
      (result) => {
        if (abort.signal.aborted) return;
        this.infoUnavailable = false;
        this.info = result;
        this.offsetMs = result?.syncOffsetMs ?? 0;
        this.settled = true;
      },
      () => {} // rejects only on abort
    );
    return () => abort.abort();
  }

  /** While a fetch runs server-side, poll until it settles. Returns the stop, for the effect. */
  poll(): () => void {
    const id = untrack(() => this.songId);
    return pollWhileVisible(() => {
      if (id === null) return;
      return getSongVideoInfo(id).then(
        (result) => {
          if (this.songId !== id) return;
          if (result && result.status !== 'Fetching') {
            this.info = result;
            this.offsetMs = result.syncOffsetMs;
            this.generation += 1;
          }
        },
        () => {}
      );
    }, POLL_MS);
  }

  /** Start a download: the auto search, a pasted URL, or a candidate the owner picked. */
  async fetch(url?: string): Promise<boolean> {
    const id = this.songId;
    if (id === null) return false;
    this.busy = true;
    try {
      const info = await fetchSongVideo(id, url);
      if (this.songId === id) this.info = info;
      return true;
    } catch {
      return false; // surfaced via info.lastError on the next poll
    } finally {
      this.busy = false;
    }
  }

  async nudge(deltaMs: number): Promise<boolean> {
    const id = this.songId;
    if (id === null) return false;
    const seq = ++this.offsetSeq;
    const next = this.offsetMs + deltaMs;
    this.offsetMs = next; // optimistic — nudging should feel live
    try {
      const info = await setSongVideoOffset(id, next);
      if (this.songId !== id) return true;
      // Also when a later nudge is on its way: should that one fail, this is what the server holds.
      if (seq > this.confirmedSeq) {
        this.confirmedSeq = seq;
        this.info = info;
      }
      if (this.offsetSeq !== seq) return true;
      this.offsetMs = info.syncOffsetMs;
      return true;
    } catch {
      if (this.songId !== id || this.offsetSeq !== seq) return true;
      this.offsetMs = this.info?.syncOffsetMs ?? 0;
      return false;
    }
  }

  async resetAuto(): Promise<boolean> {
    const id = this.songId;
    if (id === null) return false;
    const seq = ++this.offsetSeq;
    try {
      const info = await resetSongVideoOffset(id);
      if (this.songId !== id || this.offsetSeq !== seq) return true;
      this.confirmedSeq = seq;
      this.info = info;
      this.offsetMs = info.syncOffsetMs;
      return true;
    } catch {
      if (this.songId !== id || this.offsetSeq !== seq) return true;
      this.offsetMs = this.info?.syncOffsetMs ?? 0;
      return false;
    }
  }

  async remove(): Promise<void> {
    const id = this.songId;
    if (id === null) return;
    this.busy = true;
    try {
      await deleteSongVideo(id);
      if (this.songId !== id) return;
      this.offsetSeq += 1;
      this.confirmedSeq = this.offsetSeq;
      this.info = null;
      this.offsetMs = 0;
    } finally {
      this.busy = false;
    }
  }
}

function formatOffset(ms: number): string {
  const sign = ms < 0 ? '−' : '+';
  return `${sign}${(Math.abs(ms) / 1000).toFixed(1)}s`;
}

export { formatOffset as formatVideoOffset };

/** "Auto-aligned +0.3s · 92%", "Manual −1.0s", … — how the clip is lined up with the audio. */
export function videoSyncLabel(info: SongVideoInfo | null): string {
  if (!info) return '';
  switch (info.syncSource) {
    case 'SameSource':
      return 'Synced (same source)';
    case 'AutoAligned':
      return `Auto-aligned ${formatOffset(info.syncOffsetMs)}${info.syncConfidence != null ? ` · ${Math.round(info.syncConfidence * 100)}%` : ''}`;
    case 'Manual':
      return `Manual ${formatOffset(info.syncOffsetMs)}`;
    default:
      return 'Not aligned';
  }
}

/**
 * The one-line status every role sees when a video record exists but cannot play (fetching,
 * file missing, failed), or while its status cannot be read. Null when there is nothing to say.
 */
export function videoProblem(
  info: SongVideoInfo | null,
  infoUnavailable: boolean
): { text: string; tone: 'muted' | 'destructive'; busy?: boolean } | null {
  if (info?.status === 'Fetching')
    // Said so the owner knows there is nothing to wait for: the video appears by itself.
    return { text: 'Getting the video — it shows up when it’s ready', tone: 'muted', busy: true };
  if (info?.status === 'Ready' && info.fileMissing)
    return { text: 'The video file is missing', tone: 'destructive' };
  if (info?.status === 'Failed') return { text: 'The video download failed', tone: 'destructive' };
  if (!info && infoUnavailable)
    return { text: 'Video status unavailable — retrying', tone: 'muted', busy: true };
  return null;
}

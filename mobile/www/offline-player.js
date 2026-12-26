// What the offline page plays, and how it follows the device's player (the `NativeAudio` plugin).
// No DOM in here, so it can be tested: mobile/test/offline-player.test.ts.
//
// The device holds the loaded track and the ones after it, and moves on by itself when a song ends,
// also while this page sleeps. So the device is the truth about where the music is: every report
// names the tracks it has started (`trail`), and this only looks up which one that is.

/** As many as the device takes (`AudioEngine.maxUpcoming`): a locked phone plays on from these. */
const UPCOMING = 100;
/** Previous goes back to the start of the song once it has played this long. */
const RESTART_AFTER_S = 3;

/**
 * @typedef {{ id: number, url: string, title: string, artist: string, album: string,
 *   artwork?: string, cover?: string, duration?: number }} Song
 * @typedef {{ call(method: string, options?: object): Promise<any>,
 *   listen(event: string, handler: (data: any) => void): void }} Plugin
 * @typedef {{ loadId: number, seq: number, index: number, status: string, position: number,
 *   duration?: number, ended?: boolean, held?: boolean, trail?: string[], upcoming?: string[] }} PlayerState
 * @typedef {{ loadId: number, index: number }} PlaybackError
 * @typedef {{ kind: 'skipped' | 'stopped', song: Song, message: string }} PlaybackNotice
 * @typedef {{ id: number, command: string, time?: number }} RemotePress
 */

export class OfflinePlayer {
  /** @type {Song[]} */ queue = [];
  index = -1;
  playing = false;
  position = 0;
  duration = 0;
  /** @type {PlaybackNotice | null} */ error = null;

  /** Where in `queue` the device's trail starts. */
  #base = 0;
  #loadId = Math.floor(Math.random() * 1_000_000_000);
  #seq = 0;
  #failures = 0;
  #plugin;
  #onchange;

  /** @param {Plugin} plugin @param {() => void} onchange */
  constructor(plugin, onchange) {
    this.#plugin = plugin;
    this.#onchange = onchange;
    plugin.listen('state', (state) => this.#follow(state));
    plugin.listen('error', (error) => this.#failed(error));
    plugin.listen('remote', (press) => this.#pressed(press));
  }

  /** @returns {Song | null} */
  get current() {
    return this.queue[this.index] ?? null;
  }
  get hasNext() {
    return this.index >= 0 && this.index < this.queue.length - 1;
  }

  /**
   * Take over music that is already playing: this page replaced one that went away (iOS ended its
   * process, or the app lost its server) while the device played on. Tracks that are not on the
   * device are left out, since nothing can fetch them here.
   * @param {Song[]} songs everything downloaded
   */
  async adopt(songs) {
    const state = /** @type {PlayerState | null} */ (
      await this.#plugin.call('getState').catch(() => null)
    );
    if (!Array.isArray(state?.trail) || state.trail.length === 0 || this.current) return;
    const byUrl = new Map(songs.map((song) => [song.url, song]));
    const currentUrl = state.trail[state.index];
    const current = currentUrl ? byUrl.get(currentUrl) : undefined;
    if (!current) return;
    const after = (state.upcoming ?? []).flatMap((url) => byUrl.get(url) ?? []);
    this.queue = [current, ...after];
    this.index = 0;
    this.#base = -state.index;
    this.#loadId = state.loadId;
    this.#seq = state.seq;
    this.#playThrough();
    this.#sendUpcoming(state.index);
    this.#follow(state);
  }

  /** @param {Song[]} songs */
  start(songs, index = 0) {
    this.queue = [...songs];
    this.#failures = 0;
    this.error = null;
    this.#playThrough();
    this.#load(index);
  }

  /** Repeat may still be on from the web app, and this page has no button to turn it off. */
  #playThrough() {
    this.#send('setRepeatMode', { mode: 'off' });
  }

  clearError() {
    if (!this.error) return;
    this.error = null;
    this.#onchange();
  }

  retry() {
    if (!this.current) return;
    this.#failures = 0;
    this.error = null;
    this.#load(this.index, true);
  }

  toggle() {
    if (!this.current) return;
    if (this.error?.kind === 'stopped') {
      this.retry();
      return;
    }
    this.playing = !this.playing;
    this.#send(this.playing ? 'play' : 'pause', { seq: ++this.#seq });
    this.#onchange();
  }

  next() {
    if (this.hasNext) {
      this.error = null;
      this.#load(this.index + 1);
    }
  }

  previous() {
    this.error = null;
    if (this.index > 0 && this.position <= RESTART_AFTER_S) this.#load(this.index - 1);
    else this.seek(0);
  }

  /** @param {number} time */
  seek(time) {
    if (!this.current) return;
    this.position = time;
    this.#send('seek', { time, seq: ++this.#seq });
    this.#onchange();
  }

  /** @param {number} index */
  #load(index, autoplay = true) {
    this.index = index;
    this.#base = index;
    this.position = 0;
    this.playing = autoplay;
    const song = /** @type {Song} */ (this.current);
    this.duration = song.duration ?? 0;
    this.#send('loadTrack', {
      ...track(song),
      position: 0,
      autoplay,
      loadId: ++this.#loadId,
      seq: ++this.#seq
    });
    this.#sendUpcoming(0);
    this.#onchange();
  }

  /** @param {number} at the current track's place in the device's trail */
  #sendUpcoming(at) {
    const items = this.queue.slice(this.index + 1, this.index + 1 + UPCOMING).map(track);
    this.#send('setUpcoming', { items, loadId: this.#loadId, at });
    this.#send('setCommands', { next: this.hasNext, previous: true });
  }

  /** @param {PlayerState | null | undefined} state */
  #follow(state) {
    if (state?.loadId !== this.#loadId || state.seq < this.#seq || !this.current) return;
    const index = this.#base + state.index;
    if (index !== this.index && this.queue[index]) {
      this.index = index;
      this.#failures = 0;
      this.error = null;
      this.#sendUpcoming(state.index);
    }
    this.playing = state.status !== 'paused' && !state.ended;
    this.position = state.position;
    this.duration = state.duration || this.current.duration || 0;
    if (state.status === 'playing') {
      this.#failures = 0;
      if (this.error?.kind === 'stopped') this.error = null;
    }
    // The device ran out with songs still to come: one of them failed while it waited, which makes
    // the device drop it and everything behind it. A sleep timer ends a song too, but holds the rest.
    if (state.ended && !state.held && this.hasNext) {
      this.#load(this.index + 1);
      return;
    }
    this.#onchange();
  }

  /**
   * A file that will not play: on to the next one, until everything left has failed in a row.
   * @param {PlaybackError | null | undefined} error
   */
  #failed(error) {
    if (error?.loadId !== this.#loadId || this.#base + error.index !== this.index) return;
    const failed = this.current;
    this.#failures += 1;
    if (this.hasNext && this.#failures < this.queue.length) {
      this.error = failed
        ? {
            kind: 'skipped',
            song: failed,
            message: `Skipped ${failed.title}. File could not be played.`
          }
        : null;
      this.#load(this.index + 1, this.playing);
      return;
    }
    this.playing = false;
    this.error = failed
      ? {
          kind: 'stopped',
          song: failed,
          message:
            this.#failures > 1
              ? 'Playback stopped. Downloaded tracks could not be played.'
              : `Couldn’t play ${failed.title}. File could not be played.`
        }
      : null;
    this.#send('pause', { seq: ++this.#seq });
    this.#onchange();
  }

  /**
   * The lock screen, a headset, a widget. Unanswered, the device carries the press out itself.
   * @param {RemotePress} press
   */
  async #pressed({ id, command, time }) {
    const answer = await this.#plugin.call('ackRemote', { id }).catch(() => null);
    if (answer?.expired) return;
    if (command === 'next') this.next();
    else if (command === 'previous') this.previous();
    else if (command === 'seek') this.seek(time ?? 0);
    else if (command === 'toggle' || (command === 'play') !== this.playing) this.toggle();
  }

  /** @param {string} method @param {object} [options] */
  #send(method, options) {
    this.#plugin.call(method, options).catch(() => {});
  }
}

/** @param {Song} song */
function track({ url, title, artist, album, artwork }) {
  return { url, title, artist, album, artwork: artwork ?? null };
}

/**
 * The collections with something to play, each with its songs in order.
 * @param {{ songs?: (Song & { state: string })[], collections?: { id: string, title: string,
 *   subtitle: string, cover?: string, songIds: number[] }[] } | null} library
 */
export function playable(library) {
  const ready = new Map(
    (library?.songs ?? []).filter((song) => song.state === 'ready').map((song) => [song.id, song])
  );
  return (library?.collections ?? [])
    .map((collection) => ({
      ...collection,
      songs: collection.songIds.flatMap((id) => ready.get(id) ?? [])
    }))
    .filter((collection) => collection.songs.length > 0);
}

/** @template T @param {T[]} list @param {() => number} [random] @returns {T[]} */
export function shuffled(list, random = Math.random) {
  const out = [...list];
  for (let i = out.length - 1; i > 0; i -= 1) {
    const j = Math.floor(random() * (i + 1));
    [out[i], out[j]] = [/** @type {T} */ (out[j]), /** @type {T} */ (out[i])];
  }
  return out;
}

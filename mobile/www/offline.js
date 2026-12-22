// The downloads, shown by the bundled page (index.html) when the server cannot be reached: pick an
// album or playlist, play it. The web app that asked for them is not here to do it; it lives on the
// server. The native side is the `Downloads` and `NativeAudio` plugins (mobile/plugin), and the
// playing is offline-player.js.
import { OfflinePlayer, playable, shuffled } from './offline-player.js';

/**
 * @typedef {import('./offline-player.js').Plugin} Plugin
 * @typedef {{
 *   PluginHeaders?: { name: string }[],
 *   nativePromise(pluginName: string, methodName: string, options: object): Promise<any>,
 *   addListener(pluginName: string, eventName: string, handler: (data: any) => void): void
 * }} CapacitorBridge
 */

/** @returns {CapacitorBridge | undefined} */
function bridge() {
  return typeof window === 'undefined'
    ? undefined
    : /** @type {Window & { Capacitor?: CapacitorBridge }} */ (window).Capacitor;
}

/** @param {string} id @returns {HTMLElement} */
function byId(id) {
  const element = document.getElementById(id);
  if (!element) throw new Error(`Missing element #${id}`);
  return element;
}

/**
 * @template {typeof HTMLElement} T
 * @param {string} id
 * @param {T} ctor
 * @returns {InstanceType<T>}
 */
function byIdAs(id, ctor) {
  const element = byId(id);
  if (!(element instanceof ctor)) throw new Error(`Element #${id} is not a ${ctor.name}`);
  return /** @type {InstanceType<T>} */ (element);
}

/** @param {string} name @returns {Plugin | null} */
function plugin(name) {
  const cap = bridge();
  if (!cap?.PluginHeaders?.some((header) => header.name === name)) return null;
  return {
    call: (method, options) => cap.nativePromise(name, method, options ?? {}),
    listen: (event, handler) => void cap.addListener(name, event, handler)
  };
}

/** @type {OfflinePlayer | null} */
let player = null;
/** @type {ReturnType<typeof playable>} */
let collections = [];
/** @type {Set<number>} */
let readySongIds = new Set();
/** @type {string | null} */
let openId = null;
/** @type {number | null} */
let activeSongId = null;
let scrubbing = false;

/** Whether music is loaded here, which a reload of the page would interrupt. */
export const isInUse = () => player?.current != null;

/**
 * Whether a `"changed"` event payload affects playable offline downloads (a song entered or left
 * the `ready` state, collections changed, a cover arrived, or the payload is a full sync / legacy
 * empty object).
 * @param {unknown} delta
 * @param {ReadonlySet<number>} currentReadyIds
 * @returns {boolean}
 */
export function shouldRefreshFromDelta(delta, currentReadyIds) {
  if (!delta || typeof delta !== 'object') return true;
  const payload = /** @type {Record<string, unknown>} */ (delta);
  if (typeof payload.version !== 'number') return true;
  if (payload.fullSync === true) return true;
  if (payload.coverArrived === true) return true;
  if (Array.isArray(payload.collections)) return true;

  const songs = Array.isArray(payload.songs) ? payload.songs : [];
  for (const item of songs) {
    if (!item || typeof item !== 'object') continue;
    const song = /** @type {Record<string, unknown>} */ (item);
    if (song.state === 'ready') return true;
    if (typeof song.cover === 'string') return true;
    if (typeof song.id === 'number' && currentReadyIds.has(song.id)) return true;
  }

  const removed = Array.isArray(payload.removedSongIds) ? payload.removedSongIds : [];
  for (const id of removed) {
    if (typeof id === 'number' && currentReadyIds.has(id)) return true;
  }

  return false;
}

/** Shows the downloads. False when there are none to show, or this build cannot have any. */
export async function showDownloads() {
  const downloads = plugin('Downloads');
  const audio = plugin('NativeAudio');
  if (!downloads || !audio) return false;
  const read = async () => {
    collections = playable(await downloads.call('library').catch(() => null));
    readySongIds = new Set(collections.flatMap((collection) => collection.songs.map((s) => s.id)));
  };
  await read();
  if (collections.length === 0) return false;

  if (!player) {
    player = new OfflinePlayer(audio, drawPlayer);
    downloads.listen('changed', (delta) => {
      if (!shouldRefreshFromDelta(delta, readySongIds)) return;
      void read().then(draw);
    });
    wirePlayer();
    await player.adopt(collections.flatMap((collection) => collection.songs));
  }
  draw();
  drawPlayer();
  return true;
}

function draw() {
  const open = collections.find((collection) => collection.id === openId);
  byId('collections-page').hidden = Boolean(open);
  byId('collection').hidden = !open;
  if (!open) {
    byId('collections').replaceChildren(
      ...collections.map((collection) =>
        row(collection.cover, collection.title, count(collection.songs.length), () => {
          openId = collection.id;
          draw();
          window.scrollTo(0, 0);
          byId('back').focus({ preventScroll: true });
        })
      )
    );
    return;
  }
  byId('collection-title').textContent = open.title;
  byId('collection-meta').textContent = [open.subtitle, count(open.songs.length)]
    .filter(Boolean)
    .join(' · ');
  byId('songs').replaceChildren(
    ...open.songs.map((song, index) => {
      const item = row(song.cover, song.title, song.artist, () => player?.start(open.songs, index));
      item.dataset.song = String(song.id);
      return item;
    })
  );
  markPlaying();
}

/**
 * @param {string | undefined} cover
 * @param {string} title
 * @param {string} subtitle
 * @param {() => void} onclick
 */
function row(cover, title, subtitle, onclick) {
  const item = document.createElement('li');
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'row';
  const words = document.createElement('span');
  words.className = 'words';
  const name = document.createElement('span');
  name.className = 'name';
  name.textContent = title;
  const detail = document.createElement('span');
  detail.className = 'detail';
  detail.textContent = subtitle;
  words.append(name, detail);
  button.append(picture(cover), words);
  button.addEventListener('click', onclick);
  item.append(button);
  return item;
}

/** @param {string | undefined} cover */
function picture(cover) {
  const image = document.createElement('img');
  image.alt = '';
  image.loading = 'lazy';
  setCover(image, cover);
  return image;
}

/** One transparent pixel: an image with no source is drawn with a border. */
const NO_COVER = 'data:image/gif;base64,R0lGODlhAQABAAAAACH5BAEKAAEALAAAAAABAAEAAAICTAEAOw==';

/**
 * @param {HTMLImageElement} image
 * @param {string | undefined} cover
 */
function setCover(image, cover) {
  const src = cover ?? NO_COVER;
  if (image.getAttribute('src') !== src) image.src = src;
}

/** @param {number} songs */
const count = (songs) => (songs === 1 ? '1 song' : `${songs} songs`);

const openSongs = () => collections.find((collection) => collection.id === openId)?.songs ?? [];

function cancelScrub() {
  if (!scrubbing) return;
  scrubbing = false;
  drawPlayer();
}

function wirePlayer() {
  byId('back').addEventListener('click', () => {
    openId = null;
    draw();
  });
  byId('play-all').addEventListener('click', () => player?.start(openSongs()));
  byId('shuffle-all').addEventListener('click', () => player?.start(shuffled(openSongs())));
  byId('previous').addEventListener('click', () => player?.previous());
  byId('toggle').addEventListener('click', () => player?.toggle());
  byId('next').addEventListener('click', () => player?.next());
  byId('player-error-dismiss').addEventListener('click', () => player?.clearError());
  byId('player-error-retry').addEventListener('click', () => player?.retry());
  const scrubber = byIdAs('scrubber', HTMLInputElement);
  const commitScrub = () => {
    if (!scrubbing) return;
    scrubbing = false;
    player?.seek(Number(scrubber.value));
  };
  scrubber.addEventListener('input', () => {
    scrubbing = true;
    const preview = Number(scrubber.value);
    byId('time-elapsed').textContent = clock(preview);
    if (player) {
      scrubber.setAttribute('aria-valuetext', `${clock(preview)} of ${clock(player.duration)}`);
    }
  });
  scrubber.addEventListener('pointerup', commitScrub);
  scrubber.addEventListener('touchend', commitScrub);
  scrubber.addEventListener('change', () => {
    if (scrubbing) {
      commitScrub();
    } else if (player?.current && Math.round(player.position) !== Number(scrubber.value)) {
      player.seek(Number(scrubber.value));
    }
  });
  scrubber.addEventListener('pointercancel', cancelScrub);
  scrubber.addEventListener('touchcancel', cancelScrub);
  scrubber.addEventListener('blur', cancelScrub);
}

function drawPlayer() {
  const song = player?.current;
  const songId = song?.id ?? null;
  if (songId !== activeSongId) {
    activeSongId = songId;
    scrubbing = false;
  }
  const visible = Boolean(song && byId('connect').hidden);
  byId('player').hidden = !visible;
  document.body.classList.toggle('has-player', visible);
  const notice = visible ? (player?.error ?? null) : null;
  const banner = byId('player-error');
  banner.hidden = !notice;
  document.body.classList.toggle('has-player-error', Boolean(notice));
  if (notice) {
    byId('player-error-text').textContent = notice.message;
    byId('player-error-retry').hidden = notice.kind !== 'stopped';
  }
  if (!player || !song) return;
  byId('now-title').textContent = song.title;
  byId('now-artist').textContent = song.artist;
  setCover(byIdAs('now-cover', HTMLImageElement), song.cover);
  byId('toggle').setAttribute('aria-label', player.playing ? 'Pause' : 'Play');
  byId('icon-play').toggleAttribute('hidden', player.playing);
  byId('icon-pause').toggleAttribute('hidden', !player.playing);
  byIdAs('next', HTMLButtonElement).disabled = !player.hasNext;
  byId('time-duration').textContent = clock(player.duration);
  if (!scrubbing) {
    const scrubber = byIdAs('scrubber', HTMLInputElement);
    scrubber.max = String(Math.max(1, Math.round(player.duration)));
    scrubber.value = String(Math.round(player.position));
    scrubber.setAttribute(
      'aria-valuetext',
      `${clock(player.position)} of ${clock(player.duration)}`
    );
    byId('time-elapsed').textContent = clock(player.position);
  }
  markPlaying();
}

function markPlaying() {
  const id = String(player?.current?.id ?? '');
  for (const item of byId('songs').children) {
    const button = item.firstElementChild;
    if (!(item instanceof HTMLElement) || !button) continue;
    if (item.dataset.song === id) button.setAttribute('aria-current', 'true');
    else button.removeAttribute('aria-current');
  }
}

/** @param {number} seconds */
function clock(seconds) {
  const whole = Math.max(0, Math.round(seconds));
  return `${Math.floor(whole / 60)}:${String(whole % 60).padStart(2, '0')}`;
}

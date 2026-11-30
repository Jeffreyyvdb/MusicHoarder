import { describe, expect, it, vi } from 'vitest';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

/*
 * Explicit-state model check of the rule in CLAUDE.md "Formats a browser cannot play" and
 * player.svelte.ts `fallBackToConverted`: a format is remembered as unplayable for this browser
 * only once (a) the ORIGINAL stream of a song in it failed with a decode / not-supported error
 * before its metadata arrived, (b) that song's decoded stream then loaded its metadata, and (c) the
 * original answered a range request OK — and once all three happen, it is remembered.
 *
 * The real player store drives a fake audio element; every sequence of the events below, up to a
 * fixed depth, is replayed from a freshly imported store. The oracle is computed from the event
 * trace alone (which source the element held when each event fired), never from the store.
 */

const recorded = vi.hoisted(() => ({ adds: [] as string[], formats: new Set<string>() }));

vi.mock('$app/env', () => ({ browser: true }));
vi.mock('svelte-sonner', () => ({ toast: Object.assign(vi.fn(), { error: vi.fn() }) }));
vi.mock('#lib/api-client.ts', () => ({
  coverThumbUrl: () => null,
  fetchRadio: vi.fn(async () => []),
  reportSongPlayed: vi.fn(async () => {}),
  toPlayerSong: vi.fn()
}));
vi.mock('#lib/stores/songs.svelte.ts', () => ({
  songsStore: { notePlayed: vi.fn(), songsById: new Map() }
}));
vi.mock('#lib/track-list-view.svelte.ts', () => ({ artistOf: vi.fn() }));
vi.mock('#lib/audio-formats.ts', async (importOriginal) => {
  const real = await importOriginal<typeof import('#lib/audio-formats.ts')>();
  return {
    ...real,
    createUnplayableFormats: () => ({
      has: (format: string) => recorded.formats.has(format),
      add(format: string) {
        recorded.adds.push(format);
        recorded.formats.add(format);
      }
    })
  };
});

class FakeAudio extends EventTarget {
  static last: FakeAudio | null = null;
  src = '';
  preload = '';
  volume = 1;
  defaultPlaybackRate = 1;
  playbackRate = 1;
  preservesPitch = true;
  currentTime = 0;
  duration = NaN;
  paused = true;
  loop = false;
  seeking = false;
  readyState = 0;
  error: { code: number } | null = null;
  play = async () => {
    this.paused = false;
  };
  pause = () => {
    this.paused = true;
  };
  load = () => {
    this.error = null;
    this.duration = NaN;
    this.readyState = 0;
  };
  removeAttribute = () => {};
  setAttribute = () => {};
  canPlayType = () => 'maybe';
  constructor() {
    super();
    FakeAudio.last = this;
  }
}

const song = (id: number): PlayerSong => ({
  id,
  title: `Track ${id}`,
  artist: 'Artist',
  streamUrl: `/api/mh/songs/${id}/stream`,
  format: 'opus'
});

type Event =
  | 'fail-decode'
  | 'fail-src'
  | 'fail-network'
  | 'meta'
  | 'reach-ok'
  | 'reach-404'
  | 'next'
  | 'replay-1';
const EVENTS: Event[] = [
  'fail-decode',
  'fail-src',
  'fail-network',
  'meta',
  'reach-ok',
  'reach-404',
  'next',
  'replay-1'
];

async function flush() {
  for (let i = 0; i < 8; i++) await Promise.resolve();
}

const FRESH_IMPORT = import.meta.env.FORMATS_FRESH_IMPORT === '1';
const reaches: { url: string; resolve: (ok: boolean) => void }[] = [];
let loaded: {
  playerStore: typeof import('#lib/stores/player.svelte.ts').playerStore;
  audio: FakeAudio;
} | null = null;

async function player() {
  if (loaded && !FRESH_IMPORT) return loaded;
  vi.resetModules();
  vi.stubGlobal('Audio', FakeAudio);
  vi.stubGlobal('document', { hidden: true });
  vi.stubGlobal('navigator', { audioSession: { type: 'auto' }, userAgent: 'ua' });
  vi.stubGlobal(
    'fetch',
    vi.fn(
      (url: string) =>
        new Promise((resolve) => reaches.push({ url, resolve: (ok) => resolve({ ok }) }))
    )
  );
  const { playerStore, initPlayer } = await import('#lib/stores/player.svelte.ts');
  initPlayer();
  loaded = { playerStore, audio: FakeAudio.last! };
  return loaded;
}

async function run(sequence: Event[]): Promise<{ violation: string | null; pendingReach: number }> {
  while (reaches.length > 0) reaches.shift()!.resolve(false);
  await flush();
  recorded.adds = [];
  recorded.formats.clear();
  const { playerStore, audio } = await player();
  await playerStore.playSong(song(9), [song(9)]);
  await playerStore.playSong(song(1), [song(1), song(2)]);
  await flush();

  const songOfSrc = () => Number(/songs\/(\d+)\/stream/.exec(audio.src)?.[1]);
  const converted = () => audio.src.includes('format=wav');
  const metaSeen = new Set<string>();
  const suspected = new Set<number>();
  const decodedAfterSuspect = new Set<number>();
  const reachable = new Set<number>();

  for (const event of sequence) {
    const id = songOfSrc();
    switch (event) {
      case 'fail-decode':
      case 'fail-src':
      case 'fail-network': {
        const code = event === 'fail-decode' ? 3 : event === 'fail-src' ? 4 : 2;
        if (code !== 2 && !converted() && !metaSeen.has(`${id}:original`)) suspected.add(id);
        audio.error = { code };
        audio.dispatchEvent(new Event('error'));
        break;
      }
      case 'meta':
        if (converted() && suspected.has(id)) decodedAfterSuspect.add(id);
        metaSeen.add(`${id}:${converted() ? 'decoded' : 'original'}`);
        audio.duration = 200;
        audio.readyState = 1;
        audio.dispatchEvent(new Event('loadedmetadata'));
        break;
      case 'reach-ok':
      case 'reach-404': {
        const r = reaches.shift();
        if (!r) break;
        const ok = event === 'reach-ok';
        const rid = Number(/songs\/(\d+)\/stream/.exec(r.url)?.[1]);
        if (ok) reachable.add(rid);
        r.resolve(ok);
        break;
      }
      case 'next':
        metaSeen.clear();
        playerStore.playNext();
        break;
      case 'replay-1':
        metaSeen.clear();
        await playerStore.playSong(song(1), [song(1), song(2)]);
        break;
    }
    await flush();
  }

  const earned = [...decodedAfterSuspect].some((s) => reachable.has(s));
  const remembered = recorded.adds.includes('opus');
  if (remembered && !earned)
    return { violation: 'remembered without earning it', pendingReach: reaches.length };
  if (!remembered && earned && reaches.length === 0)
    return { violation: 'earned and not remembered', pendingReach: reaches.length };
  return { violation: null, pendingReach: reaches.length };
}

const DEPTH = Number(import.meta.env.FORMATS_INVARIANT_DEPTH ?? 5);

describe(`remembering an unplayable format, every sequence of ${EVENTS.length} events up to depth ${DEPTH}`, () => {
  it(
    'remembers a format exactly when the original failed before metadata, was reachable, and its decoded stream loaded',
    { timeout: 600_000 },
    async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval'] });
      const witnesses: { sequence: Event[]; violation: string }[] = [];
      let sequences = 0;
      async function dfs(prefix: Event[]) {
        const { violation } = await run(prefix);
        sequences += 1;
        if (violation) witnesses.push({ sequence: prefix, violation });
        if (prefix.length === DEPTH) return;
        for (const e of EVENTS) await dfs([...prefix, e]);
      }
      await dfs([]);
      vi.useRealTimers();
      vi.unstubAllGlobals();
      console.log(
        `audio formats: ${sequences} sequences explored; ${witnesses.length} witnesses; first ${JSON.stringify(witnesses.slice(0, 3))}`
      );
      expect(witnesses, 'remembered <=> earned').toEqual([]);
    }
  );
});

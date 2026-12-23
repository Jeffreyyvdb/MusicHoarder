import { describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';

/*
 * Explicit-state model check of the songs store against a model server, over every interleaving of
 * user actions and out-of-order server answers up to a fixed depth. The store under test is the
 * real module; only the network (`#lib/api-client.ts`) is replaced, by a model that answers each
 * request from the server state at the moment it was sent and delivers the answer whenever the
 * explorer chooses. The model mirrors api-client's side effects: a 200 to `fetchSongsIfChanged`
 * replaces the module's grantors and folder-cover election before it resolves.
 *
 * Invariants (navigation never waits on the server; songs.svelte.ts's own comments):
 *  ETAG   whenever the store offers a validator, the array it holds is exactly the one the server
 *         sent under that validator (songs, album cards and detail cards alike);
 *  PAIR   at quiescence, the grantors and folder covers describe the rows held;
 *  PLAYS  the play count shown for a song never goes down (the server's count only rises);
 *  LIKE   at quiescence after a like settled, the heart shown is the server's;
 *  FRESH  the rows held never go back to an older server version than rows already held.
 */

type Pending = { kind: string; deliver: () => void };

const net = vi.hoisted(() => {
  const state = {
    version: 0,
    liked: false,
    playCount: 0,
    pending: [] as Pending[],
    responseVersion: new WeakMap<object, { etag: string; version: number }>(),
    grantors: [] as { userId: string }[],
    coversVersion: -1,
    violations: [] as string[],
    store: null as null | { songs: ApiSong[]; albums: unknown; detailAlbums: unknown }
  };
  const etagOf = (kind: string, v: number) => `"${kind}${v}"`;
  const grantorsOf = (v: number) => [{ userId: `g${v % 2}` }];
  function defer<T>(kind: string, answer: () => T): Promise<T> {
    const value = answer();
    return new Promise<T>((resolve) => {
      state.pending.push({ kind, deliver: () => resolve(value) });
    });
  }
  function rows(v: number): ApiSong[] {
    const data = [
      {
        id: 1,
        fileName: '1.flac',
        likedAtUtc: state.liked ? 'L' : undefined,
        playCount: state.playCount
      } as ApiSong
    ];
    state.responseVersion.set(data, { etag: etagOf('s', v), version: v });
    return data;
  }
  function cards(kind: string, v: number): unknown[] {
    const data = [{ key: `${kind}${v}` }];
    state.responseVersion.set(data, { etag: etagOf(kind, v), version: v });
    return data;
  }
  function checkOffered(held: unknown, etag: string | null, what: string) {
    if (etag === null) return;
    const info = state.responseVersion.get(held as object);
    if (!info || info.etag !== etag)
      state.violations.push(
        `ETAG(${what}): offered ${etag} while holding ${info ? info.etag : 'a locally changed copy'}`
      );
  }
  return { state, etagOf, grantorsOf, defer, rows, cards, checkOffered };
});

vi.mock('#lib/api/songs.ts', () => {
  const { state, etagOf, grantorsOf, defer, rows, cards, checkOffered } = net;
  return {
    fetchSongsIfChanged: (etag: string | null) => {
      checkOffered(state.store?.songs, etag, 'songs');
      const v = state.version;
      return defer('songs', () =>
        etag === etagOf('s', v)
          ? ({ notModified: true, etag } as const)
          : ({ notModified: false, data: rows(v), etag: etagOf('s', v) } as const)
      ).then((answer) => {
        if (!answer.notModified) {
          state.grantors = grantorsOf(v);
          state.coversVersion = v;
        }
        return answer;
      });
    },
    fetchAlbumsIfChanged: (query: { merge?: boolean }, etag: string | null) => {
      const detail = query.merge === false;
      const kind = detail ? 'd' : 'a';
      checkOffered(detail ? state.store?.detailAlbums : state.store?.albums, etag, kind);
      const v = state.version;
      return defer(kind, () =>
        etag === etagOf(kind, v)
          ? { notModified: true, etag }
          : { notModified: false, data: cards(kind, v), etag: etagOf(kind, v) }
      );
    },
    fetchAlbums: () => {
      const v = state.version;
      return defer('albums-plain', () => {
        const data = [{ key: `plain${v}` }];
        return data;
      });
    },
    currentGrantors: () => state.grantors,
    likeSong: () => {
      state.liked = true;
      state.version += 1;
      return defer('like', () => ({ likedAtUtc: 'L' }));
    },
    unlikeSong: () => {
      state.liked = false;
      state.version += 1;
      return defer('unlike', () => ({ likedAtUtc: null }));
    },
    hydrateAlbums: (dtos: unknown) => dtos,
    buildArtistGroups: () => [],
    mapEnrichmentStatus: () => 'complete'
  };
});
vi.mock('#lib/api/overview.ts', () => ({
  openProgressStream: () => () => {}
}));
vi.mock('#lib/track-list-view.svelte.ts', () => ({ isTrackListSong: () => true }));

const { songsStore } = await import('./songs.svelte');
net.state.store = songsStore;

type Event =
  | 'load'
  | 'like'
  | 'play'
  | 'server-change'
  | 'reset'
  | 'refresh-albums'
  | 'open-detail'
  | `deliver-${number}`;

const ACTIONS: Event[] = [
  'load',
  'like',
  'play',
  'server-change',
  'reset',
  'refresh-albums',
  'open-detail'
];

async function flush() {
  for (let i = 0; i < 12; i++) await Promise.resolve();
}

async function drain() {
  while (net.state.pending.length > 0) {
    net.state.pending.shift()!.deliver();
    await flush();
  }
  vi.runOnlyPendingTimers();
  await flush();
}

async function fresh() {
  await drain();
  songsStore.reset();
  Object.assign(net.state, {
    version: 0,
    liked: false,
    playCount: 0,
    grantors: [],
    coversVersion: -1,
    violations: []
  });
}

const shownPlays = () => {
  const row = songsStore.songs.find((s) => s.id === 1);
  return row ? (songsStore.playStatsOf(row).playCount ?? 0) : null;
};

async function apply(event: Event) {
  const s = net.state;
  switch (event) {
    case 'load':
      void songsStore.loadSongs({ silent: true });
      break;
    case 'like':
      if (songsStore.songs.some((r) => r.id === 1)) void songsStore.toggleLike(1).catch(() => {});
      break;
    case 'play':
      s.playCount += 1;
      s.version += 1;
      songsStore.notePlayed(1);
      vi.advanceTimersByTime(1000);
      break;
    case 'server-change':
      s.version += 1;
      break;
    case 'reset':
      songsStore.reset();
      break;
    case 'refresh-albums':
      void songsStore.refreshAlbums();
      break;
    case 'open-detail':
      songsStore.ensureDetailAlbums();
      break;
    default: {
      const i = Number(event.slice('deliver-'.length));
      s.pending.splice(i, 1)[0].deliver();
    }
  }
  await flush();
}

type Outcome = { violations: string[]; pendingAfter: number };

async function run(sequence: Event[]): Promise<Outcome> {
  await fresh();
  const s = net.state;
  let plays = shownPlays();
  let heldVersion = -1;
  for (const event of sequence) {
    await apply(event);
    const now = shownPlays();
    if (event !== 'reset' && plays !== null && now !== null && now < plays)
      s.violations.push(`PLAYS: shown count fell from ${plays} to ${now} after ${event}`);
    plays = now;
    const held = s.responseVersion.get(songsStore.songs)?.version;
    if (event === 'reset') heldVersion = -1;
    if (held !== undefined) {
      if (held < heldVersion)
        s.violations.push(
          `FRESH: rows went back from server v${heldVersion} to v${held} after ${event}`
        );
      heldVersion = Math.max(heldVersion, held);
    }
    if (s.pending.length === 0 && songsStore.hasLoaded) {
      const info = s.responseVersion.get(songsStore.songs);
      const version = info?.version;
      if (version !== undefined) {
        if (JSON.stringify(songsStore.grantors) !== JSON.stringify(net.grantorsOf(version)))
          s.violations.push(
            `PAIR: grantors ${JSON.stringify(songsStore.grantors)} beside rows of v${version}`
          );
        if (s.coversVersion !== version)
          s.violations.push(
            `PAIR: folder covers of v${s.coversVersion} beside rows of v${version}`
          );
      }
      const row = songsStore.songs.find((r) => r.id === 1);
      if (row && Boolean(songsStore.likedAtOf(row)) !== s.liked && sequence.includes('like'))
        s.violations.push(
          `LIKE: heart shows ${Boolean(songsStore.likedAtOf(row))} while the server holds ${s.liked}`
        );
    }
  }
  return { violations: [...new Set(s.violations)], pendingAfter: s.pending.length };
}

const DEPTH = Number(import.meta.env.SONGS_INVARIANT_DEPTH ?? 5);

/** A violation's shape, with the specifics (versions, answers, events) erased. */
const kindOf = (v: string) =>
  v
    .replace(
      / after (load|like|play|server-change|reset|refresh-albums|open-detail|deliver-\d+)/,
      ' after _'
    )
    .replace(/\d+/g, '_');

/** The pinned counterexamples' outputs, and therefore the only violations the search may find. */
const PINNED_PLAYS = 'PLAYS: shown count fell from 1 to 0 after deliver-1';
const PINNED_LIKE = 'LIKE: heart shows true while the server holds false';
const PINNED_FRESH = 'FRESH: rows went back from server v2 to v1 after deliver-0';
const PINNED_GRANTORS = 'PAIR: grantors [{"userId":"g0"}] beside rows of v1';
const PINNED_COVERS = 'PAIR: folder covers of v2 beside rows of v1';
const KNOWN = [PINNED_PLAYS, PINNED_LIKE, PINNED_FRESH, PINNED_GRANTORS, PINNED_COVERS].map(kindOf);
const MAX_PENDING = Number(import.meta.env.SONGS_INVARIANT_MAX_PENDING ?? 3);
const EVENTS: Event[] = import.meta.env.SONGS_INVARIANT_EVENTS
  ? (import.meta.env.SONGS_INVARIANT_EVENTS.split(',') as Event[])
  : ACTIONS;
const LOADED: Event[] = ['load', 'deliver-0', 'deliver-0'];
const STARTS: Event[][] =
  import.meta.env.SONGS_INVARIANT_START === 'loaded'
    ? [LOADED]
    : import.meta.env.SONGS_INVARIANT_START === 'empty'
      ? [[]]
      : [[], LOADED];
const SENDS: Event[] = ['load', 'refresh-albums', 'open-detail', 'like'];

async function explore(): Promise<{ sequences: number; byInvariant: Map<string, Event[]> }> {
  const byInvariant = new Map<string, Event[]>();
  let sequences = 0;
  async function dfs(prefix: Event[], start: Event[]) {
    const outcome = await run([...start, ...prefix]);
    sequences += 1;
    for (const v of outcome.violations) {
      const kind = kindOf(v);
      const prev = byInvariant.get(kind);
      if (!prev || prev.length > start.length + prefix.length)
        byInvariant.set(kind, [...start, ...prefix]);
    }
    if (prefix.length === DEPTH) return;
    const options: Event[] = [
      ...(outcome.pendingAfter < MAX_PENDING ? EVENTS : EVENTS.filter((a) => !SENDS.includes(a))),
      ...Array.from({ length: outcome.pendingAfter }, (_, i) => `deliver-${i}` as Event)
    ];
    for (const next of options) await dfs([...prefix, next], start);
  }
  for (const start of STARTS) await dfs([], start);
  return { sequences, byInvariant };
}

describe(`songs store, every sequence of ${EVENTS.join('/')} up to depth ${DEPTH} from ${STARTS.length === 2 ? 'empty and loaded' : import.meta.env.SONGS_INVARIANT_START} (≤${MAX_PENDING} requests in flight)`, () => {
  it(
    'explores the space and fails on any violation but the documented counterexamples',
    { timeout: 600_000 },
    async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
      const { sequences, byInvariant } = await explore();
      vi.useRealTimers();
      const witnesses = Object.fromEntries(byInvariant);
      console.log(
        `songs store: ${sequences} sequences explored; witnesses ${JSON.stringify(witnesses)}`
      );
      const unknown = [...byInvariant]
        .filter(([kind]) => !KNOWN.includes(kind))
        .map(([kind, trace]) => `${kind}: ${trace.join(' → ')}`);
      expect(unknown, 'no violation but the documented counterexamples').toEqual([]);
    }
  );
});

describe('songs store counterexamples, replayed', () => {
  const PLAYS: Event[] = [
    'load',
    'deliver-0',
    'deliver-0',
    'like',
    'load',
    'play',
    'deliver-1',
    'deliver-1'
  ];
  const LIKE: Event[] = [
    'load',
    'deliver-0',
    'deliver-0',
    'like',
    'like',
    'deliver-1',
    'deliver-0'
  ];
  const OUT_OF_ORDER: Event[] = [
    'load',
    'deliver-0',
    'deliver-0',
    'server-change',
    'load',
    'server-change',
    'load',
    'deliver-0',
    'deliver-1',
    'deliver-1',
    'deliver-0'
  ];

  async function replay(sequence: Event[]) {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    try {
      return await run(sequence);
    } finally {
      vi.useRealTimers();
    }
  }

  it('pins the observed outputs', async () => {
    expect((await replay(PLAYS)).violations).toEqual([PINNED_PLAYS]);
    expect((await replay(LIKE)).violations).toEqual([PINNED_LIKE]);
    expect((await replay(OUT_OF_ORDER)).violations).toEqual([
      PINNED_FRESH,
      PINNED_GRANTORS,
      PINNED_COVERS
    ]);
  });

  it.fails('PLAYS: a load sent before a play never lowers the count shown after it', async () => {
    expect((await replay(PLAYS)).violations, 'shown play count is monotone').toEqual([]);
  });

  it.fails("LIKE: a like then an unlike whose answers arrive out of order leaves the server's heart", async () => {
    expect((await replay(LIKE)).violations, 'heart == server at quiescence').toEqual([]);
  });

  it.fails('FRESH and PAIR: an older load landing after a newer one changes nothing', async () => {
    expect(
      (await replay(OUT_OF_ORDER)).violations,
      'rows never regress; grantors/covers pair with rows'
    ).toEqual([]);
  });
});

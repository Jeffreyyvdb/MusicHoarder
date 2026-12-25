import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong, Grantor } from '#lib/api/songs.ts';

/*
 * The store against a model of `GET /songs/changes`, through the real api client: only `fetch` is
 * replaced. Whatever is written on the server and tapped here, in whatever order the answers land,
 * the songs a view is shown end up being the server's.
 */

type Row = ApiSong;

class ModelServer {
  rows: Row[] = [];
  grantors: Grantor[] = [];
  version = 0;
  sent = new Map<string, { rows: Row[]; grantors: Grantor[] }>();
  songsBytes: number[] = [];
  whole = 0;
  hold: Promise<void> | null = null;
  /** Leaves a removed song out of the next change, as a wrong count of what a client holds would. */
  forgetsRemoved = false;

  row = (id: number, extra: Partial<Row> = {}): Row =>
    ({ id, fileName: `${id}.flac`, title: `T${id}`, isBuilt: true, playCount: 0, ...extra }) as Row;

  edit(id: number, patch: Partial<Row>) {
    this.version += 1;
    this.rows = this.rows.map((r) => (r.id === id ? { ...r, ...patch } : r));
  }

  fetch = async (url: string, init?: RequestInit): Promise<Response> => {
    const { pathname, searchParams } = new URL(url, 'http://app.test');
    const reply = (body: unknown, headers = {}) =>
      new Response(JSON.stringify(body), {
        headers: { 'content-type': 'application/json', ...headers }
      });
    let answer: Response;
    if (pathname.endsWith('/like')) {
      const id = Number(pathname.split('/').at(-2));
      const likedAtUtc = init?.method === 'DELETE' ? undefined : `L${this.version}`;
      this.edit(id, { likedAtUtc });
      answer = reply({ id, likedAtUtc: likedAtUtc ?? null });
    } else if (pathname.endsWith('/api/albums')) {
      answer = reply({ albums: [] });
    } else if (pathname.endsWith('/songs')) {
      this.whole += 1;
      answer = reply({ songs: this.rows, grantors: this.grantors }, { etag: this.send() });
    } else {
      answer = reply(this.changesSince(searchParams.get('since')!));
      this.songsBytes.push((await answer.clone().text()).length);
    }
    // Decided when asked, delivered when released: answers cross.
    await this.hold;
    return answer;
  };

  private send(): string {
    const tag = `v${this.version}`;
    this.sent.set(tag, { rows: this.rows, grantors: this.grantors });
    return tag;
  }

  private changesSince(since: string) {
    const held = this.sent.get(since);
    const etag = this.send();
    if (!held) return { etag, songs: this.rows, grantors: this.grantors };
    const was = new Map(held.rows.map((r, i) => [r.id, i]));
    let last = -1;
    const at: number[] = [];
    this.rows.forEach((row, i) => {
      const before = was.get(row.id) ?? -1;
      if (before > last && JSON.stringify(held.rows[before]) === JSON.stringify(row)) last = before;
      else at.push(i);
    });
    const now = new Set(this.rows.map((r) => r.id));
    let check = 0;
    for (const r of this.rows) check = Math.imul(Math.imul(check, 31) + r.id, 1);
    const wrong = this.forgetsRemoved;
    this.forgetsRemoved = false;
    return {
      check,
      etag,
      at,
      songs: at.map((i) => this.rows[i]),
      removed: wrong ? [] : held.rows.filter((r) => !now.has(r.id)).map((r) => r.id),
      ...(held.grantors === this.grantors ? {} : { grantors: this.grantors })
    };
  }
}

let server: ModelServer;

beforeEach(() => {
  vi.resetModules();
  vi.useFakeTimers();
  server = new ModelServer();
  server.rows = [1, 2, 3, 4].map((id) => server.row(id));
  vi.stubGlobal('fetch', vi.fn(server.fetch));
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

async function loaded() {
  const { songsStore: store } = await import('./songs.svelte');
  const refresh = () => store.loadSongs({ silent: true });
  await refresh();
  /** Each song as a view shows it: the row, with the counts and hearts from beside it. */
  const shown = () =>
    store.songs.map((s) => {
      const { playCount, lastPlayedAtUtc } = store.playStatsOf(s);
      return {
        ...s,
        playCount,
        lastPlayedAtUtc,
        likedAtUtc: store.likedAtOf(s) ?? undefined
      } as Row;
    });
  return { store, refresh, shown };
}

const plain = (rows: Row[]) => structuredClone(rows);

describe('changes since the rows held', () => {
  it('a play here or on another device costs one row and replaces nothing', async () => {
    const { store, refresh, shown } = await loaded();
    const rows = store.songs;
    store.notePlayed(2);
    vi.runAllTimers();
    server.edit(2, { playCount: 1, lastPlayedAtUtc: 'P1' });
    await refresh();
    server.edit(3, { playCount: 9, lastPlayedAtUtc: 'P2' });
    await refresh();

    expect(store.songs).toBe(rows);
    expect(shown()).toEqual(server.rows);
    expect(server.whole).toBe(1);

    // Later a row really changes: the ones left behind come up to date with it.
    server.edit(1, { title: 'New' });
    await refresh();
    expect(store.songs).toEqual(server.rows);
    expect(server.whole).toBe(1);
  });

  it('a like already shown replaces nothing; one taken back elsewhere does', async () => {
    const { store, refresh, shown } = await loaded();
    const rows = store.songs;
    await store.toggleLike(2);
    await refresh();
    expect(store.songs).toBe(rows);
    expect(shown()).toEqual(plain(server.rows));

    server.edit(2, { likedAtUtc: undefined });
    await refresh();
    expect(store.songs).not.toBe(rows);
    expect(shown()).toEqual(plain(server.rows));
  });

  it('a patched row gives way to the server, changed or not', async () => {
    const { store, refresh, shown } = await loaded();
    store.applySongPatch(2, { title: 'Mine' });
    expect(store.songs[1].title).toBe('Mine');
    await refresh();
    expect(shown()).toEqual(server.rows);

    store.applySongPatch(2, { title: 'Mine' });
    server.edit(2, { title: 'Theirs' });
    await refresh();
    expect(shown()).toEqual(server.rows);
    expect(server.whole).toBe(1);
  });

  it('refreshes row cover URLs when a patched cover replacement converges with the server delta', async () => {
    server.rows = [
      server.row(1, {
        destinationPath: '/dest/a/1.flac',
        hasCoverArt: true,
        coverVersion: 'old-v1'
      }),
      server.row(2, {
        destinationPath: '/dest/a/2.flac',
        hasCoverArt: true,
        coverVersion: 'old-v1'
      })
    ];
    const { store, refresh } = await loaded();
    const { rowCoverUrlForSong } = await import('#lib/api/songs.ts');
    expect(rowCoverUrlForSong(store.songs[0])).toContain('v=old-v1');

    // Matches EditTrackSheet / EditAlbumSheet: patch locally first, then silent reload.
    store.applySongPatch(1, { hasCoverArt: true, coverVersion: 'new-v2' });
    store.applySongPatch(2, { hasCoverArt: true, coverVersion: 'new-v2' });
    server.edit(1, { hasCoverArt: true, coverVersion: 'new-v2' });
    server.edit(2, { hasCoverArt: true, coverVersion: 'new-v2' });
    await refresh();

    expect(rowCoverUrlForSong(store.songs[0])).toContain('v=new-v2');
    expect(rowCoverUrlForSong(store.songs[1])).toContain('v=new-v2');
  });

  it('updates api grantors on a grantor-rename-only delta', async () => {
    server.grantors = [{ userId: 'g1', displayName: 'Before', songCount: 1 }];
    const { store, refresh } = await loaded();
    const { currentGrantors } = await import('#lib/api/songs.ts');
    const rows = store.songs;
    expect(currentGrantors()).toEqual([{ userId: 'g1', displayName: 'Before', songCount: 1 }]);

    server.version += 1;
    server.grantors = [{ userId: 'g1', displayName: 'After', songCount: 1 }];
    await refresh();

    expect(store.songs).toBe(rows);
    expect(store.grantors).toEqual([{ userId: 'g1', displayName: 'After', songCount: 1 }]);
    expect(currentGrantors()).toEqual([{ userId: 'g1', displayName: 'After', songCount: 1 }]);
  });

  it('re-asks when an in-flight delta was started before a local play or patch', async () => {
    const { store, refresh, shown } = await loaded();
    server.edit(1, { playCount: 1, lastPlayedAtUtc: 'P1' });
    let release = () => {};
    server.hold = new Promise((r) => (release = r));
    const stale = refresh();

    // A local edit + play land while `stale` (which still has the old song 2) is in flight.
    store.applySongPatch(2, { title: 'Saved' });
    store.notePlayed(2);
    vi.runAllTimers();
    server.edit(2, { title: 'Saved', playCount: 1, lastPlayedAtUtc: 'P2' });
    server.hold = null;
    release();
    await stale;

    expect(store.songs[1].title).toBe('Saved');
    expect(store.playStatsOf(store.songs[1]).playCount).toBe(1);
    expect(shown()).toEqual(server.rows);
  });

  it('keeps the rows and their tag when the answer is cut off halfway, and catches up next time', async () => {
    const { store, refresh, shown } = await loaded();
    const before = plain(server.rows);
    server.edit(2, { title: 'New' });
    vi.mocked(fetch).mockImplementationOnce(
      async () =>
        new Response(
          new ReadableStream({
            start(body) {
              body.enqueue(new TextEncoder().encode('{"etag":"v1","songs":[{"id":2,"ti'));
              body.error(new TypeError('network error'));
            }
          })
        )
    );
    await refresh();
    expect(store.error).not.toBeNull();
    expect(shown()).toEqual(before);

    await refresh();
    expect(store.error).toBeNull();
    expect(shown()).toEqual(server.rows);
    expect(server.whole).toBe(1);
  });

  it('a change that does not lead to the server’s list is answered by the whole list', async () => {
    const { refresh, shown } = await loaded();
    server.rows = server.rows.filter((r) => r.id !== 2);
    server.edit(3, { title: 'New' });
    server.forgetsRemoved = true;
    await refresh();
    expect(shown()).toEqual(server.rows);
    expect(server.whole).toBe(2);

    server.edit(1, { title: 'New' });
    await refresh();
    expect(shown()).toEqual(server.rows);
    expect(server.whole).toBe(2);
  });

  it('a whole list that lands after sign-out does not leak into the next account or overwrite its covers/grantors', async () => {
    const { songsStore: store } = await import('./songs.svelte');
    const { currentGrantors, rowCoverUrlForSong } = await import('#lib/api/songs.ts');
    server.rows = [
      server.row(1, { destinationPath: '/dest/a/1.flac', hasCoverArt: true, coverVersion: 'acctA' })
    ];
    server.grantors = [{ userId: 'ga', displayName: 'Account A', songCount: 1 }];
    let releaseA = () => {};
    server.hold = new Promise((r) => (releaseA = r));
    const lateA = store.loadSongs({ silent: true });

    // Sign out while Account A's cold GET /songs is in flight, then sign in as Account B.
    store.reset();
    server.hold = null;
    server.rows = [
      server.row(1, { destinationPath: '/dest/b/1.flac', hasCoverArt: true, coverVersion: 'acctB' })
    ];
    server.grantors = [{ userId: 'gb', displayName: 'Account B', songCount: 1 }];
    server.version += 1;
    await store.loadSongs({ silent: true });

    expect(store.grantors).toEqual([{ userId: 'gb', displayName: 'Account B', songCount: 1 }]);
    expect(currentGrantors()).toEqual([{ userId: 'gb', displayName: 'Account B', songCount: 1 }]);
    expect(rowCoverUrlForSong(store.songs[0])).toContain('v=acctB');

    // Now Account A's slow response resolves: it must be ignored completely.
    releaseA();
    await lateA;

    expect(store.songs).toEqual(server.rows);
    expect(store.grantors).toEqual([{ userId: 'gb', displayName: 'Account B', songCount: 1 }]);
    expect(currentGrantors()).toEqual([{ userId: 'gb', displayName: 'Account B', songCount: 1 }]);
    expect(rowCoverUrlForSong(store.songs[0])).toContain('v=acctB');
    expect(store.error).toBeNull();
  });

  it('an in-flight refreshAlbums does not write Account A albums back after reset', async () => {
    const { songsStore: store } = await import('./songs.svelte');
    const albumsA = [
      {
        key: 'a',
        title: 'Secret A',
        artist: 'Artist A',
        trackIds: [1],
        trackCount: 1
      }
    ];
    let resolveAlbums: (res: Response) => void = () => {};
    vi.mocked(fetch).mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveAlbums = resolve;
        })
    );

    const pending = store.refreshAlbums();
    store.reset();
    resolveAlbums(
      new Response(JSON.stringify({ albums: albumsA }), {
        headers: { 'content-type': 'application/json' }
      })
    );
    await pending;

    expect(store.albums).toEqual([]);
  });

  it('a change that lands after a sign-out is not applied and does not retry while signed out', async () => {
    const { store, refresh } = await loaded();
    server.edit(2, { title: 'New' });
    let release = () => {};
    server.hold = new Promise((r) => (release = r));
    const late = refresh();
    store.reset();
    server.hold = null;
    server.rows = [server.row(50)];
    server.version += 1;
    release();
    await late;
    expect(store.songs).toEqual([]);
    expect(store.error).toBeNull();
    expect(server.whole).toBe(1);
  });

  it.each([1, 2, 3, 4, 5, 6])(
    'ends on the server’s songs after anything, seed %i',
    async (seed) => {
      let state = seed * 7919;
      const random = (n: number) => {
        state = (Math.imul(state, 1103515245) + 12345) & 0x7fffffff;
        return (state >> 8) % n;
      };
      const { store, refresh, shown } = await loaded();
      let nextId = 100;
      const open: Promise<unknown>[] = [];
      for (let step = 0; step < 400; step++) {
        const id = server.rows[random(Math.max(1, server.rows.length))]?.id ?? 0;
        switch (random(12)) {
          case 0:
            store.notePlayed(id);
            server.edit(id, {
              playCount: (server.rows.find((r) => r.id === id)?.playCount ?? 0) + 1
            });
            break;
          case 1:
            store.notePlayed(id); // never reported
            break;
          case 2:
            open.push(store.toggleLike(id));
            break;
          case 3:
            server.edit(id, { likedAtUtc: random(2) ? `S${step}` : undefined });
            break;
          case 4:
            server.edit(id, { title: `T${random(3)}` });
            break;
          case 5: {
            server.version += 1;
            const rows = [...server.rows];
            rows.splice(random(rows.length + 1), 0, server.row(nextId++));
            server.rows = rows;
            break;
          }
          case 6:
            server.version += 1;
            server.rows = server.rows.filter((r) => r.id !== id);
            break;
          case 7: {
            server.version += 1;
            const rows = server.rows.filter((r) => r.id !== id);
            const moved = server.rows.find((r) => r.id === id);
            if (moved) rows.splice(random(rows.length + 1), 0, moved);
            server.rows = rows;
            break;
          }
          case 8:
            store.applySongPatch(id, { title: 'Patched' });
            break;
          case 9:
            server.version += 1;
            server.grantors = [{ userId: `g${random(3)}`, displayName: null, songCount: 1 }];
            break;
          case 10:
            server.sent.clear(); // a restart
            break;
          default: {
            let release = () => {};
            server.hold = random(2) ? new Promise((r) => (release = r)) : null;
            open.push(refresh());
            setTimeout(release, random(5) * 400);
          }
        }
        await vi.advanceTimersByTimeAsync(random(4) * 300);
        if (step % 20 === 0) {
          server.hold = null;
          await vi.runAllTimersAsync();
          await Promise.all(open.splice(0));
          // Older answers may have landed last (see songs.invariants.test.ts); the next one settles it.
          await refresh();
          expect(shown(), `step ${step}`).toEqual(plain(server.rows));
          expect(store.grantors, `step ${step}`).toEqual(server.grantors);
          expect([...store.songsById.keys()]).toEqual(server.rows.map((r) => r.id));
        }
      }
    }
  );
});

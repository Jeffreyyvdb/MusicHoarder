import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  ApiError,
  currentGrantors,
  fetchAlbumsIfChanged,
  fetchSongsIfChanged,
  resetGrantors
} from '#lib/api-client.ts';

/**
 * The two library lists can be asked for conditionally: "send it only if it is not the copy I
 * hold". These pin what goes on the wire and what each answer turns into — in particular that a
 * 304 is only ever "keep what you have" for a caller that said it has something.
 */

const fetchMock = vi.fn();

const json = (body: unknown, init: ResponseInit = {}) =>
  new Response(JSON.stringify(body), {
    ...init,
    headers: { 'content-type': 'application/json', ...init.headers }
  });
const notModified = (etag: string) => new Response(null, { status: 304, headers: { etag } });

/** The headers of the request the client last made, lower-cased. */
function sentHeaders(): Record<string, string> {
  const init = fetchMock.mock.lastCall?.[1] as RequestInit | undefined;
  return Object.fromEntries(new Headers(init?.headers).entries());
}

beforeEach(() => {
  fetchMock.mockReset();
  vi.stubGlobal('fetch', fetchMock);
  resetGrantors();
});

afterEach(() => vi.unstubAllGlobals());

describe('fetchSongsIfChanged', () => {
  it('asks outright when no copy is held, and hands back the validator with the rows', async () => {
    fetchMock.mockResolvedValue(
      json({ songs: [{ id: 1 }], grantors: [] }, { headers: { etag: 'W/"s1"' } })
    );

    const answer = await fetchSongsIfChanged(null);

    expect(fetchMock.mock.lastCall?.[0]).toBe('/api/mh/songs?includeDeleted=false');
    expect(sentHeaders()).not.toHaveProperty('if-none-match');
    // no-cache lets the browser offer its own stored copy, so reopening the app costs a 304.
    expect((fetchMock.mock.lastCall?.[1] as RequestInit).cache).toBe('no-cache');
    expect(answer).toEqual({
      notModified: false,
      data: [{ id: 1 }],
      grantors: [],
      etag: 'W/"s1"'
    });
  });

  it('asks what changed since the copy held, and leaves what came with that copy alone', async () => {
    const shared = [{ userId: 'u1', displayName: 'Nina', songCount: 2 }];
    fetchMock.mockResolvedValueOnce(
      json({ songs: [{ id: 1 }], grantors: shared }, { headers: { etag: 'W/"s1"' } })
    );
    const first = await fetchSongsIfChanged(null);
    expect(first).toEqual({
      notModified: false,
      data: [{ id: 1 }],
      grantors: shared,
      etag: 'W/"s1"'
    });
    // Caller applies grantors/covers only after confirming the response belongs to the live session.
    expect(currentGrantors()).toEqual([]);

    fetchMock.mockResolvedValueOnce(
      json({ etag: 'W/"s2"', count: 2, songs: [{ id: 5 }], grantors: [], at: [1], removed: [] })
    );
    const answer = await fetchSongsIfChanged('W/"s1"');

    expect(fetchMock.mock.lastCall?.[0]).toBe('/api/mh/songs/changes?since=W%2F%22s1%22');
    // no-store: the rows live in the store only.
    expect((fetchMock.mock.lastCall?.[1] as RequestInit).cache).toBe('no-store');
    expect(answer).toEqual({
      notModified: false,
      changes: {
        since: 'W/"s1"',
        etag: 'W/"s2"',
        songs: [{ id: 5 }],
        at: [1],
        removed: [],
        grantors: []
      }
    });
    expect(currentGrantors()).toEqual([]);
  });

  it('takes the same tag back as "unchanged", and an answer without places as a whole list', async () => {
    fetchMock.mockResolvedValueOnce(
      json({ etag: 'W/"s1"', count: 1, songs: [], at: [], removed: [] })
    );
    expect(await fetchSongsIfChanged('W/"s1"')).toEqual({ notModified: true, etag: 'W/"s1"' });

    // The server was restarted: it does not know the tag.
    fetchMock.mockResolvedValueOnce(
      json({ etag: 'W/"s9"', count: 1, songs: [{ id: 7 }], grantors: [] })
    );
    expect(await fetchSongsIfChanged('W/"s1"')).toEqual({
      notModified: false,
      data: [{ id: 7 }],
      grantors: [],
      etag: 'W/"s9"'
    });
  });

  it('asks a server that has no such route for the list, conditionally', async () => {
    fetchMock.mockResolvedValueOnce(json({}, { status: 404 }));
    fetchMock.mockResolvedValueOnce(notModified('W/"s1"'));

    const answer = await fetchSongsIfChanged('W/"s1"');

    expect(fetchMock.mock.lastCall?.[0]).toBe('/api/mh/songs?includeDeleted=false');
    expect(sentHeaders()['if-none-match']).toBe('W/"s1"');
    expect(answer).toEqual({ notModified: true, etag: 'W/"s1"' });
  });

  it('refuses a 304 to a request that named no copy', async () => {
    // There would be nothing to keep. It fails like any other bad answer, so the caller shows an
    // error and tries again, rather than treating an empty store as a loaded library.
    fetchMock.mockResolvedValue(notModified('W/"s1"'));

    const failure = await fetchSongsIfChanged(null).catch((err: unknown) => err);

    expect(failure).toBeInstanceOf(ApiError);
    expect((failure as ApiError).status).toBe(304);
  });

  it('fails like any other request when the server says no', async () => {
    fetchMock.mockResolvedValue(json({ error: 'unauthenticated' }, { status: 401 }));

    const failure = await fetchSongsIfChanged('W/"s1"').catch((err: unknown) => err);

    expect(failure).toBeInstanceOf(ApiError);
    expect((failure as ApiError).status).toBe(401);
    expect((failure as ApiError).code).toBe('unauthenticated');
  });
});

describe('fetchAlbumsIfChanged', () => {
  it('builds the same request per query, with the validator alongside', async () => {
    fetchMock.mockImplementation(async () =>
      json({ albums: [{ key: 'a' }] }, { headers: { etag: 'W/"a1"' } })
    );

    const grid = await fetchAlbumsIfChanged({}, null);
    expect(fetchMock.mock.lastCall?.[0]).toBe('/api/mh/api/albums');
    expect(grid).toEqual({ notModified: false, data: [{ key: 'a' }], etag: 'W/"a1"' });

    await fetchAlbumsIfChanged({ builtOnly: false, merge: false }, 'W/"d1"');
    expect(fetchMock.mock.lastCall?.[0]).toBe('/api/mh/api/albums?builtOnly=false&merge=false');
    expect(sentHeaders()['if-none-match']).toBe('W/"d1"');
  });
});

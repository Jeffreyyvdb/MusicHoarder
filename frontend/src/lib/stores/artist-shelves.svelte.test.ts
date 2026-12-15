import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ArtistDiscography, ArtistSuggestion, FollowedArtist } from '#lib/api-client.ts';

const api = vi.hoisted(() => ({
  fetchFollowing: vi.fn(),
  fetchArtistSuggestions: vi.fn(),
  fetchArtistDiscography: vi.fn(),
  followArtist: vi.fn()
}));
vi.mock('#lib/api-client.ts', () => api);

function followed(id: number, name: string): FollowedArtist {
  return {
    id,
    deezerArtistId: String(id),
    name,
    pictureUrl: null,
    releaseKinds: ['album', 'ep'],
    autoDownload: true,
    followedAtUtc: '2026-11-23T00:00:00Z',
    lastCheckedAtUtc: null,
    nextCheckAtUtc: null,
    lastError: null,
    newReleaseCount: 0
  };
}

function suggestion(artist: string, deezerArtistId?: string): ArtistSuggestion {
  return { artist, plays: 5, songs: 3, lastPlayedAtUtc: '2026-11-22T00:00:00Z', deezerArtistId };
}

function discography(
  id: string | null,
  candidates: ArtistDiscography['candidates'] = []
): ArtistDiscography {
  return {
    artist: 'x',
    catalog: {
      status: id ? 'linked' : 'unconfirmed',
      deezerArtistId: id,
      name: null,
      pictureUrl: null,
      fans: 0
    },
    candidates,
    follow: null,
    releases: [],
    releasesUnavailable: false,
    downloadsEnabled: true
  };
}

async function loadShelves(follows: FollowedArtist[], suggestions: ArtistSuggestion[]) {
  vi.resetModules();
  api.fetchFollowing.mockResolvedValue({
    follows,
    recent: [],
    monitorEnabled: true,
    downloadsEnabled: true
  });
  api.fetchArtistSuggestions.mockResolvedValue(suggestions);
  const { artistShelves } = await import('./artist-shelves.svelte.ts');
  await artistShelves.load();
  return artistShelves;
}

describe('artist shelves', () => {
  beforeEach(() => {
    for (const fn of Object.values(api)) fn.mockReset();
  });

  it('follows a proven suggestion directly and moves it onto the Following shelf in name order', async () => {
    const shelves = await loadShelves(
      [followed(1, 'Zed')],
      [suggestion('Abel', '7'), suggestion('Bo')]
    );
    api.followArtist.mockResolvedValue(followed(7, 'Abel'));

    await expect(shelves.follow(suggestion('Abel', '7'))).resolves.toBe('followed');

    expect(api.fetchArtistDiscography).not.toHaveBeenCalled();
    expect(api.followArtist).toHaveBeenCalledWith({ deezerArtistId: '7', artist: 'Abel' });
    expect(shelves.follows?.map((f) => f.name)).toEqual(['Abel', 'Zed']);
    expect(shelves.suggestions?.map((s) => s.artist)).toEqual(['Bo']);
    expect(shelves.pending.size).toBe(0);
  });

  it('tells the caller about the follow while the suggestion is still on its shelf', async () => {
    const shelves = await loadShelves([], [suggestion('Abel', '7')]);
    api.followArtist.mockResolvedValue(followed(7, 'Abel'));
    const seen: { id: number; suggested: string[]; following: string[] }[] = [];

    await shelves.follow(suggestion('Abel', '7'), (f) =>
      seen.push({
        id: f.id,
        suggested: shelves.suggestions?.map((s) => s.artist) ?? [],
        following: shelves.follows?.map((x) => x.name) ?? []
      })
    );

    expect(seen).toEqual([{ id: 7, suggested: ['Abel'], following: [] }]);
  });

  it('proves an unlinked suggestion through the artist lookup before following', async () => {
    const shelves = await loadShelves([], [suggestion('Bo')]);
    api.fetchArtistDiscography.mockResolvedValue(discography('9'));
    api.followArtist.mockResolvedValue(followed(9, 'Bo'));

    await expect(shelves.follow(suggestion('Bo'))).resolves.toBe('followed');

    expect(api.followArtist).toHaveBeenCalledWith({ deezerArtistId: '9', artist: 'Bo' });
    expect(shelves.suggestions).toEqual([]);
  });

  it('sends someone who may pick to the choice when several catalog artists share the name', async () => {
    const shelves = await loadShelves([], [suggestion('Bo')]);
    const candidate = { id: '1', name: 'Bo', pictureUrl: null, fans: 0, albumCount: 1 };
    api.fetchArtistDiscography.mockResolvedValue({
      ...discography(null, [candidate, { ...candidate, id: '2' }]),
      canChooseCatalogArtist: true
    });

    await expect(shelves.follow(suggestion('Bo'))).resolves.toBe('needs-choice');

    expect(api.followArtist).not.toHaveBeenCalled();
  });

  it('sends anyone who may not pick to the search when several share the name, and follows nothing', async () => {
    const shelves = await loadShelves([], [suggestion('Bo')]);
    const candidate = { id: '1', name: 'Bo', pictureUrl: null, fans: 0, albumCount: 1 };
    api.fetchArtistDiscography.mockResolvedValue(
      discography(null, [candidate, { ...candidate, id: '2' }])
    );

    await expect(shelves.follow(suggestion('Bo'))).resolves.toBe('needs-search');

    expect(api.followArtist).not.toHaveBeenCalled();
    expect(shelves.suggestions?.map((s) => s.artist)).toEqual(['Bo']);
    expect(shelves.pending.size).toBe(0);
  });

  it('says not-found when the catalog has no artist of that name', async () => {
    const shelves = await loadShelves([], [suggestion('Bo')]);
    api.fetchArtistDiscography.mockResolvedValue(discography(null));

    await expect(shelves.follow(suggestion('Bo'))).resolves.toBe('not-found');
    expect(api.followArtist).not.toHaveBeenCalled();
  });

  it('a refresh asked before a follow does not undo it', async () => {
    const shelves = await loadShelves([followed(1, 'Zed')], [suggestion('Abel', '7')]);
    let answer: (value: unknown) => void = () => {};
    api.fetchFollowing.mockReturnValue(new Promise((resolve) => (answer = resolve)));
    api.fetchArtistSuggestions.mockResolvedValue([suggestion('Abel', '7')]);
    const refresh = shelves.load();
    api.followArtist.mockResolvedValue(followed(7, 'Abel'));

    await shelves.follow(suggestion('Abel', '7'));
    answer({
      follows: [followed(1, 'Zed')],
      recent: [],
      monitorEnabled: true,
      downloadsEnabled: true
    });
    await refresh;

    expect(shelves.follows?.map((f) => f.name)).toEqual(['Abel', 'Zed']);
    expect(shelves.suggestions).toEqual([]);
  });

  it('keeps the last shelves when a refresh fails', async () => {
    const shelves = await loadShelves([followed(1, 'Zed')], [suggestion('Bo')]);
    api.fetchFollowing.mockRejectedValue(new Error('offline'));
    api.fetchArtistSuggestions.mockRejectedValue(new Error('offline'));

    await shelves.load();

    expect(shelves.follows?.map((f) => f.name)).toEqual(['Zed']);
    expect(shelves.suggestions?.map((s) => s.artist)).toEqual(['Bo']);
  });

  it('marks settled once the first load answers, or after the wait budget expires', async () => {
    vi.useFakeTimers();
    try {
      vi.resetModules();
      let resolveFollows: (value: unknown) => void = () => {};
      let resolveSuggestions: (value: unknown) => void = () => {};
      api.fetchFollowing.mockReturnValue(new Promise((r) => (resolveFollows = r)));
      api.fetchArtistSuggestions.mockReturnValue(new Promise((r) => (resolveSuggestions = r)));
      const { artistShelves } = await import('./artist-shelves.svelte.ts');

      expect(artistShelves.settled).toBe(false);
      const pending = artistShelves.load();

      await vi.advanceTimersByTimeAsync(1499);
      expect(artistShelves.settled).toBe(false);

      await vi.advanceTimersByTimeAsync(1);
      expect(artistShelves.settled).toBe(true);

      resolveFollows({ follows: [], recent: [], monitorEnabled: true, downloadsEnabled: true });
      resolveSuggestions([]);
      await pending;
      expect(artistShelves.settled).toBe(true);
    } finally {
      vi.useRealTimers();
    }
  });

  it('matches localeCompare ordering across mixed-case and accented names on follow', async () => {
    const existing = [
      followed(1, 'Éclair'),
      followed(2, 'Björk'),
      followed(3, 'Café'),
      followed(4, 'Alpha')
    ];
    const added = followed(5, 'cafe');

    const expectedByLocaleCompare = [...existing, added].sort((a, b) =>
      a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })
    );

    const shelves = await loadShelves(existing, [suggestion(added.name, '5')]);
    api.followArtist.mockResolvedValue(added);

    await shelves.follow(suggestion(added.name, '5'));

    expect(shelves.follows?.map((f) => f.id)).toEqual(expectedByLocaleCompare.map((f) => f.id));
  });

  it('uses hoisted Intl.Collator instead of String.prototype.localeCompare on follow', async () => {
    const existing = [followed(1, 'Café'), followed(2, 'Björk'), followed(3, 'Éclair')];
    const added = followed(4, 'Alpha');

    const shelves = await loadShelves(existing, [suggestion(added.name, '4')]);
    api.followArtist.mockResolvedValue(added);

    const localeCompareSpy = vi.spyOn(String.prototype, 'localeCompare');
    try {
      await shelves.follow(suggestion(added.name, '4'));
      expect(localeCompareSpy).not.toHaveBeenCalled();
    } finally {
      localeCompareSpy.mockRestore();
    }
  });
});

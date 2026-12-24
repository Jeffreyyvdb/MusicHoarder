import { flushSync } from 'svelte';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import {
  fetchArtistImages,
  getArtistImageUrl,
  type ArtistPortrait
} from '#lib/api/artist-images.ts';
import { useArtistPortraits } from './artist-portraits.svelte.ts';

vi.mock('#lib/api/artist-images.ts', async (importOriginal) => {
  const actual = await importOriginal<typeof import('#lib/api/artist-images.ts')>();
  return {
    ...actual,
    fetchArtistImages: vi.fn()
  };
});

const fetchArtistImagesMock = vi.mocked(fetchArtistImages);

function deferred<T>() {
  let resolvePromise!: (value: T) => void;
  let rejectPromise!: (reason?: unknown) => void;
  const promise = new Promise<T>((resolve, reject) => {
    resolvePromise = resolve;
    rejectPromise = reject;
  });
  return { promise, resolve: resolvePromise, reject: rejectPromise };
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  flushSync();
}

function makePortrait(slug: string): ArtistPortrait {
  return {
    url: `https://cdn.example.test/${slug}.jpg`,
    large: `https://cdn.example.test/${slug}-large.jpg`
  };
}

describe('useArtistPortraits', () => {
  beforeEach(() => {
    fetchArtistImagesMock.mockReset();
  });

  it('skips fetching for empty labels and resets portraits when transitioning to empty', async () => {
    let labels = $state<readonly string[]>([]);
    let handle!: ReturnType<typeof useArtistPortraits>;

    const cleanup = $effect.root(() => {
      handle = useArtistPortraits(() => labels);
    });

    try {
      flushSync();
      expect(fetchArtistImagesMock).not.toHaveBeenCalled();
      expect(handle.portraits.size).toBe(0);

      const loaded = new Map<string, ArtistPortrait>([['Daft Punk', makePortrait('daft-punk')]]);
      fetchArtistImagesMock.mockResolvedValueOnce(loaded);

      labels = ['Daft Punk'];
      flushSync();
      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);
      expect(fetchArtistImagesMock).toHaveBeenCalledWith(['Daft Punk']);

      await flushMicrotasks();
      expect(handle.portraits.get('Daft Punk')).toEqual(makePortrait('daft-punk'));

      labels = [];
      flushSync();
      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);
      expect(handle.portraits.size).toBe(0);
    } finally {
      cleanup();
    }
  });

  it('deduplicates unchanged label lists and refetches only when labels change', async () => {
    let labels = $state<readonly string[]>(['Aphex Twin', 'Boards of Canada']);
    let handle!: ReturnType<typeof useArtistPortraits>;

    fetchArtistImagesMock.mockResolvedValueOnce(
      new Map<string, ArtistPortrait>([['Aphex Twin', makePortrait('aphex-twin')]])
    );

    const cleanup = $effect.root(() => {
      handle = useArtistPortraits(() => labels);
    });

    try {
      flushSync();
      await flushMicrotasks();
      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);
      expect(fetchArtistImagesMock).toHaveBeenCalledWith(['Aphex Twin', 'Boards of Canada']);

      // Replacing the array with identical labels produces the same \u0001 key — no refetch.
      labels = ['Aphex Twin', 'Boards of Canada'];
      flushSync();
      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);

      // Adding or reordering labels changes the key — triggers a new bulk fetch.
      fetchArtistImagesMock.mockResolvedValueOnce(
        new Map<string, ArtistPortrait>([['Four Tet', makePortrait('four-tet')]])
      );
      labels = ['Aphex Twin', 'Boards of Canada', 'Four Tet'];
      flushSync();
      await flushMicrotasks();

      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(2);
      expect(fetchArtistImagesMock).toHaveBeenLastCalledWith([
        'Aphex Twin',
        'Boards of Canada',
        'Four Tet'
      ]);
      expect(handle.portraits.get('Four Tet')).toEqual(makePortrait('four-tet'));
    } finally {
      cleanup();
    }
  });

  it('ignores stale responses when labels change or the effect root unmounts', async () => {
    const first = deferred<Map<string, ArtistPortrait>>();
    const second = deferred<Map<string, ArtistPortrait>>();
    const third = deferred<Map<string, ArtistPortrait>>();
    fetchArtistImagesMock
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise)
      .mockReturnValueOnce(third.promise);

    let labels = $state<readonly string[]>(['Artist A']);
    let handle!: ReturnType<typeof useArtistPortraits>;

    const cleanup = $effect.root(() => {
      handle = useArtistPortraits(() => labels);
    });

    flushSync();
    expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);

    // Switch labels before the first request resolves.
    labels = ['Artist B'];
    flushSync();
    expect(fetchArtistImagesMock).toHaveBeenCalledTimes(2);

    // Resolve the newer request first, then the stale request.
    second.resolve(new Map([['Artist B', makePortrait('artist-b')]]));
    await flushMicrotasks();
    expect(handle.portraits.get('Artist B')).toEqual(makePortrait('artist-b'));

    first.resolve(new Map([['Artist A', makePortrait('artist-a')]]));
    await flushMicrotasks();
    expect(handle.portraits.get('Artist B')).toEqual(makePortrait('artist-b'));
    expect(handle.portraits.has('Artist A')).toBe(false);

    // Start a third request, unmount before it resolves, and verify it does not overwrite state.
    labels = ['Artist C'];
    flushSync();
    expect(fetchArtistImagesMock).toHaveBeenCalledTimes(3);

    cleanup();

    third.resolve(new Map([['Artist C', makePortrait('artist-c')]]));
    await flushMicrotasks();
    expect(handle.portraits.get('Artist B')).toEqual(makePortrait('artist-b'));
    expect(handle.portraits.has('Artist C')).toBe(false);
  });

  it('swallows fetch errors cleanly and falls back via urlFor', async () => {
    fetchArtistImagesMock.mockRejectedValueOnce(new Error('network down'));

    let handle!: ReturnType<typeof useArtistPortraits>;
    const cleanup = $effect.root(() => {
      handle = useArtistPortraits(() => ['Radiohead']);
    });

    try {
      flushSync();
      await flushMicrotasks();

      expect(fetchArtistImagesMock).toHaveBeenCalledTimes(1);
      expect(handle.portraits.size).toBe(0);
      expect(handle.urlFor('Radiohead')).toBe(getArtistImageUrl('Radiohead'));
    } finally {
      cleanup();
    }
  });

  it('returns cached portrait URLs from urlFor and falls back to getArtistImageUrl when absent', async () => {
    fetchArtistImagesMock.mockResolvedValueOnce(
      new Map<string, ArtistPortrait>([['Portishead', makePortrait('portishead')]])
    );

    let handle!: ReturnType<typeof useArtistPortraits>;
    const cleanup = $effect.root(() => {
      handle = useArtistPortraits(() => ['Portishead', 'Massive Attack']);
    });

    try {
      flushSync();
      await flushMicrotasks();

      expect(handle.urlFor('Portishead')).toBe('https://cdn.example.test/portishead.jpg');
      expect(handle.urlFor('Massive Attack')).toBe(getArtistImageUrl('Massive Attack'));
    } finally {
      cleanup();
    }
  });
});

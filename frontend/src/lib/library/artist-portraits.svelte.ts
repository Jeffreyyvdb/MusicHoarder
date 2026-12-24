import {
  fetchArtistImages,
  getArtistImageUrl,
  type ArtistPortrait
} from '#lib/api/artist-images.ts';

export interface ArtistPortraitsHandle {
  readonly portraits: ReadonlyMap<string, ArtistPortrait>;
  urlFor(label: string): string;
}

/**
 * Reactively bulk-fetches cached artist portraits for the labels returned by `getLabels`,
 * deduplicating unchanged label lists via a `\u0001`-delimited key and cancelling stale
 * in-flight responses when labels change or the caller unmounts.
 */
export function useArtistPortraits(getLabels: () => readonly string[]): ArtistPortraitsHandle {
  let portraits = $state<ReadonlyMap<string, ArtistPortrait>>(new Map());
  const labelsKey = $derived(getLabels().join('\u0001'));

  $effect(() => {
    const key = labelsKey;
    if (key === '') {
      portraits = new Map();
      return;
    }
    let cancelled = false;
    // eslint-disable-next-line local/no-silent-fetch-catch -- artist portraits fall back cleanly to per-name / album art
    void fetchArtistImages(key.split('\u0001'))
      .then((map) => {
        if (!cancelled) portraits = map;
      })
      .catch(() => {});
    return () => {
      cancelled = true;
    };
  });

  return {
    get portraits() {
      return portraits;
    },
    urlFor(label: string): string {
      return portraits.get(label)?.url ?? getArtistImageUrl(label);
    }
  };
}

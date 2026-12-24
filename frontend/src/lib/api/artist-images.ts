import { API_PREFIX } from '#lib/library-requests.ts';

/**
 * Artist portrait endpoint: redirects to a verified Spotify/Deezer portrait (cached server-side by
 * normalized name) or 404s — callers fall back to an album cover / initials tile on error.
 */
export function getArtistImageUrl(name: string): string {
  return `${API_PREFIX}/api/artists/image?name=${encodeURIComponent(name)}&v=2`;
}

/** One artist's cached portrait, as the bulk map returns it: grid-sized `url` plus the hero `large`. */
export interface ArtistPortrait {
  url: string;
  large: string;
}

/** Max names per bulk request (the server's cap is 150). */
const ARTIST_IMAGES_CHUNK = 120;

/**
 * Max encoded length of one request's `names` value. Kestrel refuses a request line over 8 KB, and
 * a non-Latin or long classical name percent-encodes to several times its length, so a count
 * alone is not enough.
 */
const ARTIST_IMAGES_QUERY_BUDGET = 6000;

/** Splits names into requests that each stay under both the name cap and the encoded-length budget. */
export function chunkArtistNames(names: readonly string[]): string[][] {
  const chunks: string[][] = [];
  let current: string[] = [];
  let length = 0;
  for (const name of new Set(names)) {
    const encoded = encodeURIComponent(name).length + 3; // + the %0A separator
    // A single name over the budget cannot be asked for in bulk; its tile keeps the per-name URL.
    if (encoded > ARTIST_IMAGES_QUERY_BUDGET) continue;
    if (current.length >= ARTIST_IMAGES_CHUNK || length + encoded > ARTIST_IMAGES_QUERY_BUDGET) {
      chunks.push(current);
      current = [];
      length = 0;
    }
    current.push(name);
    length += encoded;
  }
  if (current.length > 0) chunks.push(current);
  return chunks;
}

/**
 * Fetch cached portraits for many artists in a handful of requests instead of one redirect per
 * tile. Names go newline-separated (commas occur inside artist names); each name is
 * encodeURIComponent'd. Artists without a cached row are simply absent — the API enqueues them
 * for background prefetch, and the caller keeps its per-name fallback for those.
 */
export async function fetchArtistImages(
  names: readonly string[]
): Promise<Map<string, ArtistPortrait>> {
  const map = new Map<string, ArtistPortrait>();
  await Promise.all(
    chunkArtistNames(names).map(async (chunk) => {
      const query = chunk.map((n) => encodeURIComponent(n)).join('%0A');
      try {
        const res = await fetch(`${API_PREFIX}/api/artists/images?names=${query}`);
        if (!res.ok) return;
        const body = (await res.json()) as {
          images?: Record<string, { url: string | null; large: string | null } | null>;
        };
        for (const name of chunk) {
          const entry = body.images?.[name];
          if (entry?.url) map.set(name, { url: entry.url, large: entry.large ?? entry.url });
        }
      } catch {
        // Best-effort: missing portraits fall back to the per-name endpoint / album cover.
      }
    })
  );
  return map;
}

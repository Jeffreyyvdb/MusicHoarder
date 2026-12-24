import * as fc from 'fast-check';
import { brotliDecompressSync, gunzipSync } from 'node:zlib';
import { describe, expect, it } from 'vitest';

import { compressBody, type ProxyEncoding } from './proxy-compression.ts';

const songList = fc
  .array(
    fc.record({
      id: fc.nat(),
      title: fc.stringMatching(/^[A-Za-z ]{1,30}$/),
      artist: fc.constantFrom('Nina Simone', 'Otis Redding', 'Kanye West', 'Daft Punk'),
      album: fc.stringMatching(/^[A-Za-z ]{1,20}$/)
    }),
    { minLength: 40, maxLength: 400 }
  )
  .map((songs) => new TextEncoder().encode(JSON.stringify({ songs })));

/** Cut points into a body: the pieces the API's answer happens to reach the proxy in. */
const cuts = fc.array(fc.double({ min: 0, max: 1, noNaN: true }), { maxLength: 8 });

function inPieces(bytes: Uint8Array, at: number[]): ReadableStream<Uint8Array> {
  const offsets = [...new Set(at.map((f) => Math.floor(f * bytes.length)))].sort((a, b) => a - b);
  const bounds = [0, ...offsets.filter((o) => o > 0 && o < bytes.length), bytes.length];
  const pieces = bounds.slice(1).map((end, i) => bytes.slice(bounds[i], end));
  return new ReadableStream({
    start(controller) {
      for (const piece of pieces) controller.enqueue(piece);
      controller.close();
    }
  });
}

async function compressed(body: ReadableStream<Uint8Array>, encoding: ProxyEncoding) {
  return Buffer.from(await new Response(compressBody(body, encoding)).arrayBuffer());
}

describe('proxy compression', () => {
  it('decodes back to the very bytes the API sent (765a3818)', async () => {
    await fc.assert(
      fc.asyncProperty(
        songList,
        cuts,
        fc.constantFrom<ProxyEncoding>('br', 'gzip'),
        async (bytes, at, encoding) => {
          const out = await compressed(inPieces(bytes, at), encoding);
          const decoded = encoding === 'br' ? brotliDecompressSync(out) : gunzipSync(out);
          expect(decoded.equals(Buffer.from(bytes))).toBe(true);
        }
      ),
      { numRuns: 50 }
    );
  });
});

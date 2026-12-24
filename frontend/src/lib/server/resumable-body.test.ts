import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { resumableBody } from './resumable-body.ts';

const FILE = Uint8Array.from({ length: 1000 }, (_, i) => i % 251);

/** An answer that sends `FILE[start..]` in pieces and breaks off before `until`. */
function answer(
  start: number,
  until: number,
  options: { range?: boolean; etag?: string; total?: number; silent?: boolean } = {}
): Response {
  let at = start;
  const body = new ReadableStream<Uint8Array>({
    pull(controller) {
      if (at < until) {
        const end = Math.min(at + 90, until);
        controller.enqueue(FILE.slice(at, end));
        at = end;
      } else if (until === FILE.length || options.silent) controller.close();
      else controller.error(new Error('connection reset'));
    }
  });
  const range = options.range ?? start > 0;
  const headers = new Headers({
    'accept-ranges': 'bytes',
    'content-length': String(FILE.length - start)
  });
  if (range) {
    headers.set(
      'content-range',
      `bytes ${start}-${FILE.length - 1}/${options.total ?? FILE.length}`
    );
  }
  if (options.etag) headers.set('etag', options.etag);
  return new Response(body, { status: range ? 206 : 200, headers });
}

const read = async (body: ReadableStream<Uint8Array> | null) =>
  new Uint8Array(await new Response(body).arrayBuffer());

/** Reads to the end while the clock runs through every retry pause. */
async function settle<T>(work: Promise<T>): Promise<T> {
  work.catch(() => {});
  await vi.advanceTimersByTimeAsync(60_000);
  return work;
}

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('resumableBody', () => {
  const client = new AbortController().signal;

  it('joins the rest of the file on where the connection dropped, however often it does', async () => {
    const asked: string[] = [];
    const next = [answer(300, 700), answer(700, 1000)];
    const body = resumableBody(
      answer(0, 300),
      async (range) => {
        asked.push(range);
        return next.shift()!;
      },
      client
    );
    expect(await settle(read(body))).toEqual(FILE);
    expect(asked).toEqual(['bytes=300-999', 'bytes=700-999']);
  });

  it('resumes a range request within its own range, and a body that ends early without an error', async () => {
    const body = resumableBody(
      answer(100, 400, { silent: true }),
      async (range) => {
        expect(range).toBe('bytes=400-999');
        return answer(400, 1000);
      },
      client
    );
    expect(await settle(read(body))).toEqual(FILE.slice(100));
  });

  it('waits out an API that is not reachable or not ready yet', async () => {
    const fetchRange = vi
      .fn<(range: string) => Promise<Response>>()
      .mockRejectedValueOnce(new Error('refused'))
      .mockResolvedValueOnce(new Response(null, { status: 503 }))
      .mockResolvedValueOnce(answer(300, 1000));
    expect(await settle(read(resumableBody(answer(0, 300), fetchRange, client)))).toEqual(FILE);
  });

  it.each([
    ['another size', () => answer(300, 1000, { total: 1001 })],
    ['another version', () => answer(300, 1000, { etag: '"new"' })],
    ['the whole file', () => answer(0, 1000)],
    ['not found', () => new Response(null, { status: 404 })]
  ])('never joins on an answer that is not the rest of the same file: %s', async (_, reply) => {
    const fetchRange = vi.fn(async () => reply());
    await expect(settle(read(resumableBody(answer(0, 300), fetchRange, client)))).rejects.toThrow(
      'connection reset'
    );
    expect(fetchRange).toHaveBeenCalledTimes(1);
  });

  it('gives up on an API that stays away', async () => {
    const fetchRange = vi.fn(() => Promise.reject<Response>(new Error('refused')));
    await expect(settle(read(resumableBody(answer(0, 300), fetchRange, client)))).rejects.toThrow(
      'connection reset'
    );
  });

  it('asks for nothing once the listener has left', async () => {
    const left = new AbortController();
    const fetchRange = vi.fn(async () => answer(300, 1000));
    const body = resumableBody(answer(0, 300), fetchRange, left.signal);
    left.abort();
    await expect(settle(read(body))).rejects.toThrow();
    expect(fetchRange).not.toHaveBeenCalled();
  });

  it('leaves a body alone when its rest could not be asked for', () => {
    const compressed = answer(0, 1000);
    compressed.headers.set('content-encoding', 'br');
    const noRanges = answer(0, 1000);
    noRanges.headers.delete('accept-ranges');
    for (const response of [compressed, noRanges]) {
      expect(resumableBody(response, async () => answer(0, 1), client)).toBe(response.body);
    }
  });
});

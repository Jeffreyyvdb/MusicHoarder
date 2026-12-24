/**
 * The body of a proxied file, finished from the API that replaced the one it started on.
 *
 * A deploy stops the old API seconds after the new one is healthy, in the middle of any song it is
 * sending. The listener's own connection is to this server, which outlives it, so the rest of the
 * file is asked for again as a byte range and joined on where the first answer broke off.
 */

/** How long a broken body may go without a single new byte before the client is told. */
const GIVE_UP_MS = 30_000;
/** Pauses before each new attempt; the last one repeats. */
const RETRY_DELAYS_MS = [0, 250, 500, 1000, 2000];

type ByteRange = { start: number; end: number; total: number };

function parseContentRange(value: string | null): ByteRange | null {
  const match = /^bytes (\d+)-(\d+)\/(\d+)$/.exec(value ?? '');
  return match ? { start: Number(match[1]), end: Number(match[2]), total: Number(match[3]) } : null;
}

/** The bytes of the file `response` holds, or null when the rest of it could not be asked for. */
function resumableRange(response: Response): ByteRange | null {
  if (response.headers.has('content-encoding')) return null;
  const length = Number(response.headers.get('content-length'));
  if (!Number.isSafeInteger(length) || length <= 0) return null;
  if (response.status === 200 && response.headers.get('accept-ranges') === 'bytes') {
    return { start: 0, end: length - 1, total: length };
  }
  if (response.status !== 206) return null;
  const range = parseContentRange(response.headers.get('content-range'));
  return range && range.end - range.start + 1 === length ? range : null;
}

/**
 * `response`'s body, resumed through `fetchRange` whenever the connection behind it drops. A body
 * that cannot be resumed (no length, no range support, compressed) is returned as it is.
 *
 * Bytes are joined only when the new answer is for the same file: the same size and the same ETag.
 * Anything else ends the body with an error, as a dropped connection did before.
 */
export function resumableBody(
  response: Response,
  fetchRange: (range: string) => Promise<Response>,
  client: AbortSignal
): ReadableStream<Uint8Array> | null {
  const range = resumableRange(response);
  if (!response.body || !range) return response.body;

  const etag = response.headers.get('etag');
  let reader = response.body.getReader();
  let next = range.start;
  let lastByteAt = Date.now();
  let attempts = 0;

  /** Points `reader` at the rest of the file. Throws when there is no use in trying again. */
  async function resume(cause: unknown): Promise<void> {
    void reader.cancel().catch(() => {});
    for (;;) {
      if (client.aborted || Date.now() - lastByteAt > GIVE_UP_MS) throw cause;
      const delay = RETRY_DELAYS_MS[Math.min(attempts, RETRY_DELAYS_MS.length - 1)];
      attempts += 1;
      await new Promise((resolve) => setTimeout(resolve, delay));
      if (client.aborted) throw cause;

      let answer: Response;
      try {
        answer = await fetchRange(`bytes=${next}-${range!.end}`);
      } catch {
        continue;
      }
      const got = parseContentRange(answer.headers.get('content-range'));
      if (
        answer.status === 206 &&
        answer.body &&
        got?.start === next &&
        got.end === range!.end &&
        got.total === range!.total &&
        answer.headers.get('etag') === etag
      ) {
        reader = answer.body.getReader();
        return;
      }
      void answer.body?.cancel().catch(() => {});
      // Busy or still starting: ask again. Any other answer will not change.
      if (answer.status < 500) throw cause;
    }
  }

  return new ReadableStream<Uint8Array>(
    {
      async pull(controller) {
        for (;;) {
          let cause: unknown;
          try {
            const { done, value } = await reader.read();
            if (!done) {
              if (value.length === 0) continue;
              controller.enqueue(value);
              next += value.length;
              lastByteAt = Date.now();
              attempts = 0;
              if (next > range.end) controller.close();
              return;
            }
            cause = new Error('The API closed the connection before the end of the file');
          } catch (error) {
            cause = error;
          }
          // The wait for data counts for nothing here: a paused listener leaves a body unread for
          // minutes, and its connection may have dropped long before anyone asked for more.
          if (attempts === 0) lastByteAt = Date.now();
          await resume(cause);
        }
      },
      cancel: (reason) => reader.cancel(reason)
    },
    { highWaterMark: 0 }
  );
}

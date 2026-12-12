/**
 * The one way the app polls the API: `fn` every `intervalMs`, but only while the page is visible.
 *
 * A bare `setInterval` keeps firing in a background tab and in the installed app while it sits in
 * the background, so every banner and status poll kept asking the server something nobody could
 * see. Here the timer stops when the page is hidden, and the page catches up with one call the
 * moment it is shown again, then resumes the cadence.
 *
 * If `fn` returns a Promise/thenable, ticks and visibility catch-ups are skipped while the prior
 * invocation is still pending so slow responses never stack overlapping requests.
 *
 * The returned function stops it for good — hand it straight back from an `$effect` or `onMount`.
 * `local/no-bare-poll` flags a bare `setInterval` anywhere in `src` and points here; a timer that is
 * not a poll of the server (the player's clocks, Connect's heartbeat) says why on its disable line.
 */
export interface PollOptions {
  /** Call `fn` once right away, whether or not the page is visible (a first load). */
  immediate?: boolean;
  /**
   * Minimum milliseconds since the last run before a visibility-return catch-up fires immediately.
   * Defaults to `0` (always catch up on visibility return).
   */
  visibilityCooldownMs?: number;
  /** Optional timestamp (ms since epoch) of the most recent run before this poll started. */
  lastRunAt?: number | null;
}

function isPromiseLike(value: unknown): value is PromiseLike<unknown> {
  return (
    value !== null &&
    (typeof value === 'object' || typeof value === 'function') &&
    typeof (value as { then?: unknown }).then === 'function'
  );
}

export function poll(
  fn: () => unknown,
  intervalMs: number,
  {
    immediate = false,
    visibilityCooldownMs = 0,
    lastRunAt: initialLastRunAt = null
  }: PollOptions = {}
): () => void {
  if (typeof document === 'undefined') return () => {};

  let timer: ReturnType<typeof setInterval> | null = null;
  let stopped = false;
  let inFlight = false;
  let lastRunAt: number | null = initialLastRunAt;

  const run = () => {
    if (stopped || inFlight) return;
    lastRunAt = Date.now();
    inFlight = true;
    let isAsync = false;
    try {
      const result = fn();
      if (isPromiseLike(result)) {
        const clear = () => {
          inFlight = false;
        };
        result.then(clear, clear);
        isAsync = true;
      }
    } finally {
      if (!isAsync) inFlight = false;
    }
  };

  const start = () => {
    // eslint-disable-next-line local/no-bare-poll -- this is the helper the rule points to
    if (!stopped && timer === null) timer = setInterval(run, intervalMs);
  };
  const pause = () => {
    if (timer !== null) clearInterval(timer);
    timer = null;
  };
  const onVisibility = () => {
    if (stopped) return;
    if (document.visibilityState === 'hidden') {
      pause();
    } else if (timer === null) {
      // Back in view: resume the timer, and catch up now unless still inside the cooldown window.
      start();
      if (
        visibilityCooldownMs <= 0 ||
        lastRunAt === null ||
        Date.now() - lastRunAt >= visibilityCooldownMs
      ) {
        run();
      }
    }
  };

  document.addEventListener('visibilitychange', onVisibility);
  if (immediate) run();
  if (document.visibilityState !== 'hidden') start();

  return () => {
    stopped = true;
    pause();
    document.removeEventListener('visibilitychange', onVisibility);
  };
}

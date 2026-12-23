import { isChunkLoadError } from '#lib/chunk-load-error.ts';

export type LazyOverlayErrorInfo = {
  error: unknown;
  isChunkError: boolean;
  /** The load failed because a deploy replaced this tab's build: only `reload` can fix it. */
  updateReady: boolean;
  reload: () => void;
};

export type LazyOverlayState = {
  failed: boolean;
  lastError: unknown;
  isChunkError: boolean;
  updateReady: boolean;
};

export type LazyOverlayControllerOptions<T> = {
  load: () => Promise<{ default: T }>;
  maxAutoRetries?: number;
  retryDelayMs?: number;
  isOnline?: () => boolean;
  /** Asked once retries run out, before the failure is shown, so the first message is the right one. */
  isNewBuildLive?: () => Promise<boolean>;
  schedule?: (fn: () => void, delayMs: number) => ReturnType<typeof setTimeout>;
  cancelSchedule?: (id: ReturnType<typeof setTimeout>) => void;
  onLoadStart?: () => void;
  onLoaded: (component: T) => void;
  onStateChange: (state: LazyOverlayState) => void;
  onExhaustedError: (err: unknown, isChunkError: boolean) => void;
};

export type LazyOverlayController = {
  setActive: (active: boolean) => void;
  retry: () => void;
  handleOnline: () => void;
  destroy: () => void;
};

/**
 * Coordinates dynamic-import loading for `LazyOverlay` with bounded automatic retries for
 * transient failures and a single automatic recovery attempt when the browser comes back online.
 */
export function createLazyOverlayController<T>(
  options: LazyOverlayControllerOptions<T>
): LazyOverlayController {
  const maxAutoRetries = Math.max(0, options.maxAutoRetries ?? 1);
  const retryDelayMs = Math.max(0, options.retryDelayMs ?? 400);
  const isOnline =
    options.isOnline ?? (() => (typeof navigator === 'undefined' ? true : navigator.onLine));
  const schedule = options.schedule ?? ((fn, delay) => setTimeout(fn, delay));
  const cancelSchedule = options.cancelSchedule ?? ((id) => clearTimeout(id));

  let active = false;
  let loaded = false;
  let loading = false;
  let failed = false;
  let lastError: unknown = null;
  let updateReady = false;
  let destroyed = false;
  let autoRetryCount = 0;
  let retriedOnOnline = false;
  let retryTimer: ReturnType<typeof setTimeout> | null = null;
  let runToken = 0;

  function emitState() {
    options.onStateChange({
      failed,
      lastError,
      isChunkError: failed ? isChunkLoadError(lastError) : false,
      updateReady: failed && updateReady
    });
  }

  function clearRetryTimer() {
    if (retryTimer !== null) {
      cancelSchedule(retryTimer);
      retryTimer = null;
    }
  }

  function startLoad(isAutoRetry = false) {
    if (destroyed || !active || loaded || loading || failed) return;
    clearRetryTimer();
    loading = true;
    if (!isAutoRetry) {
      options.onLoadStart?.();
    }
    const token = ++runToken;

    void Promise.resolve()
      .then(() => options.load())
      .then((mod) => {
        if (destroyed || token !== runToken) return;
        loading = false;
        loaded = true;
        failed = false;
        lastError = null;
        autoRetryCount = 0;
        retriedOnOnline = false;
        emitState();
        options.onLoaded(mod.default);
      })
      .catch(async (err) => {
        if (destroyed || token !== runToken) return;

        // Retry transiently only while online and within the bounded retry cap.
        if (isOnline() && autoRetryCount < maxAutoRetries) {
          loading = false;
          autoRetryCount += 1;
          const delay = retryDelayMs * autoRetryCount;
          retryTimer = schedule(() => {
            retryTimer = null;
            if (!destroyed && active && !loaded && !failed) {
              startLoad(true);
            }
          }, delay);
          return;
        }

        const newBuildLive = options.isNewBuildLive
          ? await options.isNewBuildLive().catch(() => false)
          : false;
        if (destroyed || token !== runToken) return;

        loading = false;
        failed = true;
        updateReady = newBuildLive;
        lastError = err;
        const chunkErr = isChunkLoadError(err);
        emitState();
        options.onExhaustedError(err, chunkErr);
      });
  }

  return {
    setActive(nextActive: boolean) {
      if (destroyed) return;
      active = nextActive;
      if (!active) {
        runToken += 1;
        loading = false;
        clearRetryTimer();
        if (failed || lastError !== null) {
          failed = false;
          lastError = null;
          emitState();
        }
        autoRetryCount = 0;
        retriedOnOnline = false;
        return;
      }
      if (!loaded && !loading && !failed && retryTimer === null) {
        startLoad();
      }
    },

    retry() {
      if (destroyed || loaded) return;
      clearRetryTimer();
      runToken += 1;
      loading = false;
      failed = false;
      lastError = null;
      autoRetryCount = 0;
      retriedOnOnline = false;
      emitState();
      if (active) {
        startLoad();
      }
    },

    handleOnline() {
      if (destroyed || !active || !failed || loaded || loading || retriedOnOnline) return;
      retriedOnOnline = true;
      // Perform a single recovery attempt on reconnect without re-entering a timer loop.
      autoRetryCount = maxAutoRetries;
      failed = false;
      lastError = null;
      emitState();
      startLoad();
    },

    destroy() {
      destroyed = true;
      runToken += 1;
      clearRetryTimer();
    }
  };
}

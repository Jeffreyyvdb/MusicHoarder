/**
 * Focus-throttled controller for `VersionUpdateBanner`.
 *
 * The backend refreshes GitHub Releases every 8 hours (`UpdateCheckIntervalHours = 8`), while
 * `fetchLatestVersion()` intentionally keeps `cache: 'no-store'` for manual checks in Settings.
 * This controller checks once on mount and throttles `window` `focus` re-checks to a 30-minute
 * cooldown since the last successful fetch, pausing refreshes while a higher-priority banner
 * suppresses this one.
 */
import { fetchLatestVersion, type LatestVersionInfo } from '#lib/api/version.ts';

export const VERSION_FOCUS_COOLDOWN_MS = 30 * 60 * 1000;

export interface VersionUpdateControllerOptions {
  fetcher?: () => Promise<LatestVersionInfo>;
  isSuppressed?: () => boolean;
  cooldownMs?: number;
  onInfo?: (info: LatestVersionInfo | null) => void;
}

export interface VersionUpdateController {
  readonly info: LatestVersionInfo | null;
  readonly lastSuccessAt: number | null;
  mount(): () => void;
  onSuppressedChange(suppressed: boolean): void;
  refresh(): Promise<void>;
}

export function createVersionUpdateController(
  options: VersionUpdateControllerOptions = {}
): VersionUpdateController {
  const fetcher = options.fetcher ?? fetchLatestVersion;
  const isSuppressed = options.isSuppressed ?? (() => false);
  const cooldownMs = options.cooldownMs ?? VERSION_FOCUS_COOLDOWN_MS;

  let info = $state<LatestVersionInfo | null>(null);
  let lastSuccessAt: number | null = null;
  let inFlight = false;
  let mounted = false;
  let wasSuppressed = false;

  function isStale(): boolean {
    return lastSuccessAt === null || Date.now() - lastSuccessAt >= cooldownMs;
  }

  async function refresh(): Promise<void> {
    if (inFlight) return;
    inFlight = true;
    try {
      const next = await fetcher();
      info = next;
      lastSuccessAt = Date.now();
      options.onInfo?.(next);
    } catch {
      info = null;
      options.onInfo?.(null);
    } finally {
      inFlight = false;
    }
  }

  function onFocus(): void {
    if (isSuppressed() || !isStale()) return;
    void refresh();
  }

  function onSuppressedChange(suppressed: boolean): void {
    const prev = wasSuppressed;
    wasSuppressed = suppressed;
    if (mounted && prev && !suppressed && isStale()) {
      void refresh();
    }
  }

  function mount(): () => void {
    mounted = true;
    wasSuppressed = isSuppressed();
    if (!wasSuppressed) {
      void refresh();
    }
    if (typeof window !== 'undefined') {
      window.addEventListener('focus', onFocus);
    }
    return () => {
      mounted = false;
      if (typeof window !== 'undefined') {
        window.removeEventListener('focus', onFocus);
      }
    };
  }

  return {
    get info() {
      return info;
    },
    get lastSuccessAt() {
      return lastSuccessAt;
    },
    mount,
    onSuppressedChange,
    refresh
  };
}

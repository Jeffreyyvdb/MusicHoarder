import { soulseek, type SongUpgradeView } from '#lib/api-client.ts';
import { offersMusicSources } from '#lib/native/ios-limits.ts';

/** Formats the in-flight Soulseek quality upgrade status as a short action label. */
export function formatUpgradeActiveLabel(
  upgrade: SongUpgradeView | null | undefined
): string | null {
  if (!upgrade?.active) return null;
  switch (upgrade.status) {
    case 'Queued':
      return 'Queued…';
    case 'Searching':
      return 'Searching…';
    case 'Downloading':
      return 'Downloading…';
    case 'AwaitingIngest':
      return 'Processing…';
    default:
      return 'Upgrading…';
  }
}

/** Formats a settled (non-active) Soulseek quality upgrade outcome as a muted status note. */
export function formatUpgradeTerminalNote(
  upgrade: SongUpgradeView | null | undefined
): string | null {
  if (!upgrade || upgrade.active) return null;
  switch (upgrade.status) {
    case 'Completed':
      return 'Upgraded to a better copy.';
    case 'NotFound':
      return upgrade.error
        ? `No better copy found — ${upgrade.error}`
        : 'No better copy found on Soulseek.';
    case 'Failed':
      return upgrade.error ? `Upgrade failed — ${upgrade.error}` : 'Upgrade failed.';
    case 'Deferred':
      return upgrade.error
        ? `Provider was unavailable — ${upgrade.error}. Will retry automatically.`
        : 'Provider was unavailable. Will retry automatically.';
    default:
      return null;
  }
}

/**
 * Probes whether Soulseek is configured for owner views that offer music sources.
 * Returns a cancellation cleanup function suitable for returning directly from a Svelte `$effect`.
 */
export function probeSoulseekConfigured(
  isOwner: boolean,
  onResult: (configured: boolean) => void
): () => void {
  // Owner-only endpoint; skip probing for friends, demo, or builds without music sources.
  if (!isOwner || !offersMusicSources()) {
    return () => {};
  }
  let cancelled = false;
  void soulseek
    .getStatus()
    .then((status) => {
      if (!cancelled) onResult(status.configured);
    })
    .catch(() => {
      // Endpoint unavailable (not owner / not configured) — keep the action hidden.
    });
  return () => {
    cancelled = true;
  };
}

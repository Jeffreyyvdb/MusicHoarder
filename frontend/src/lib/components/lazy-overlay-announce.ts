import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

/**
 * Announces an opt-in `LazyOverlay` loading transition through the persistent polite live region.
 * Returns `false` (no-op) when `message` is omitted, `null`, or blank so non-status placeholders
 * and self-announcing children stay silent.
 */
export function announceLazyOverlayLoading(
  message: string | null | undefined,
  channel?: string
): boolean {
  if (!message) return false;
  return liveAnnouncer.announce(message, {
    politeness: 'polite',
    channel
  });
}

/**
 * Announces an opt-in `LazyOverlay` chunk load failure through the persistent assertive live
 * region. Returns `false` (no-op) when `message` is omitted, `null`, or blank so callers that
 * render a self-announcing `LoadErrorState` do not double-announce.
 */
export function announceLazyOverlayError(
  message: string | null | undefined,
  channel?: string
): boolean {
  if (!message) return false;
  return liveAnnouncer.announce(message, {
    politeness: 'assertive',
    channel
  });
}

import { liveAnnouncer, type LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';

export type SkeletonRegionAnnouncementInput = {
  announce: boolean;
  label: string;
  politeness?: LivePoliteness;
  channel?: string;
  throttleMs?: number;
};

/**
 * Emits a loading announcement through the persistent `liveAnnouncer` when `announce` is true.
 * Returns `true` if accepted by `liveAnnouncer`, or `false` if suppressed, blank, or throttled.
 */
export function announceSkeletonLoading({
  announce,
  label,
  politeness = 'polite',
  channel,
  throttleMs
}: SkeletonRegionAnnouncementInput): boolean {
  if (!announce) return false;
  return liveAnnouncer.announce(label, {
    politeness,
    channel,
    throttleMs
  });
}

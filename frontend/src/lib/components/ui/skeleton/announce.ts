import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

export type SkeletonRegionAnnouncementInput = {
  announce: boolean;
  label: string;
};

/**
 * Emits a loading announcement through the persistent `liveAnnouncer` when `announce` is true.
 * Returns `true` if accepted by `liveAnnouncer`, or `false` if suppressed or blank.
 */
export function announceSkeletonLoading({
  announce,
  label
}: SkeletonRegionAnnouncementInput): boolean {
  if (!announce) return false;
  return liveAnnouncer.announce(label);
}

import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

export type LoadErrorAnnouncementInput = {
  announce: boolean;
  title: string;
  detail?: string | null;
  channel?: string;
};

export function formatLoadErrorAnnouncement(title: string, detail?: string | null): string {
  return detail ? `${title}. ${detail}` : title;
}

/**
 * Emits an assertive announcement through `liveAnnouncer` when `announce` is true.
 * Returns `true` if accepted by `liveAnnouncer`, or `false` if suppressed/blank.
 */
export function announceLoadError({
  announce,
  title,
  detail,
  channel
}: LoadErrorAnnouncementInput): boolean {
  if (!announce) return false;
  return liveAnnouncer.announce(formatLoadErrorAnnouncement(title, detail), {
    politeness: 'assertive',
    channel
  });
}

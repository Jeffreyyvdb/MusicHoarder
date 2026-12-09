export type QueueSectionBounds = { start: number; end: number };

export type QueueRowMoveCapabilities = {
  canMoveUp: boolean;
  canMoveDown: boolean;
  canMoveToTop: boolean;
};

/** Determines which single-pointer move actions apply to a row inside its queue section. */
export function queueRowMoveCapabilities(
  pos: number,
  section: QueueSectionBounds
): QueueRowMoveCapabilities {
  return {
    canMoveUp: pos > section.start,
    canMoveDown: pos < section.end - 1,
    canMoveToTop: pos > section.start
  };
}

export function formatQueueMoveAnnouncement(
  title: string,
  to: number,
  section: QueueSectionBounds
): string {
  return `${title}, moved to ${to - section.start + 1} of ${section.end - section.start}`;
}

export function formatQueueRemoveAnnouncement(title: string): string {
  return `${title} removed from the queue`;
}

export function formatQueueClearAnnouncement(count: number): string {
  return `Cleared ${count} ${count === 1 ? 'song' : 'songs'} from the queue`;
}

export function formatQueueRestoreAnnouncement(count: number): string {
  return `Restored ${count} ${count === 1 ? 'song' : 'songs'} to the queue`;
}

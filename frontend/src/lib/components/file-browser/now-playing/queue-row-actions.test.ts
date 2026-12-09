import { describe, expect, it } from 'vitest';
import {
  formatQueueClearAnnouncement,
  formatQueueMoveAnnouncement,
  formatQueueRemoveAnnouncement,
  formatQueueRestoreAnnouncement,
  queueRowMoveCapabilities
} from './queue-row-actions.ts';

describe('queueRowMoveCapabilities', () => {
  it('hides all move actions for a single-track section', () => {
    expect(queueRowMoveCapabilities(2, { start: 2, end: 3 })).toEqual({
      canMoveUp: false,
      canMoveDown: false,
      canMoveToTop: false
    });
  });

  it('allows only Move down for the first row of a multi-track section', () => {
    expect(queueRowMoveCapabilities(0, { start: 0, end: 4 })).toEqual({
      canMoveUp: false,
      canMoveDown: true,
      canMoveToTop: false
    });
  });

  it('allows all move actions for a middle row', () => {
    expect(queueRowMoveCapabilities(3, { start: 2, end: 5 })).toEqual({
      canMoveUp: true,
      canMoveDown: true,
      canMoveToTop: true
    });
  });

  it('allows Move up and Move to top for the last row', () => {
    expect(queueRowMoveCapabilities(4, { start: 2, end: 5 })).toEqual({
      canMoveUp: true,
      canMoveDown: false,
      canMoveToTop: true
    });
  });
});

describe('queue announcement formatting', () => {
  it('reports 1-based position within the section', () => {
    expect(formatQueueMoveAnnouncement('Says', 2, { start: 2, end: 5 })).toBe(
      'Says, moved to 1 of 3'
    );
    expect(formatQueueMoveAnnouncement('Blurred', 4, { start: 2, end: 5 })).toBe(
      'Blurred, moved to 3 of 3'
    );
  });

  it('reports track removal', () => {
    expect(formatQueueRemoveAnnouncement('Says')).toBe('Says removed from the queue');
  });

  it('reports clearing hand-added tracks with singular and plural counts', () => {
    expect(formatQueueClearAnnouncement(1)).toBe('Cleared 1 song from the queue');
    expect(formatQueueClearAnnouncement(4)).toBe('Cleared 4 songs from the queue');
  });

  it('reports restoring cleared tracks with singular and plural counts', () => {
    expect(formatQueueRestoreAnnouncement(1)).toBe('Restored 1 song to the queue');
    expect(formatQueueRestoreAnnouncement(4)).toBe('Restored 4 songs to the queue');
  });
});

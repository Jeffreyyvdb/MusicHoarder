import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

vi.mock('#lib/components/ui/bottom-sheet/index.ts', () => ({
  Root: (renderer: unknown, props?: { children?: (r: unknown) => void }) => {
    props?.children?.(renderer);
  }
}));

const sheetModule = (await import('./WishlistSourcePickerSheet.svelte')) as unknown as {
  default: typeof import('./WishlistSourcePickerSheet.svelte').default;
  WISHLIST_PICKER_SEARCH_CHANNEL: string;
  formatCandidateCountAnnouncement: (count: number) => string;
  announceCandidateSearchResult: (
    count: number,
    options: { aborted: boolean; error: string | null }
  ) => boolean;
};

const {
  WISHLIST_PICKER_SEARCH_CHANNEL,
  formatCandidateCountAnnouncement,
  announceCandidateSearchResult
} = sheetModule;

beforeEach(() => {
  liveAnnouncer.reset();
});

afterEach(() => {
  vi.restoreAllMocks();
  liveAnnouncer.reset();
});

describe('WishlistSourcePickerSheet live status, alert, and liveAnnouncer announcements', () => {
  it('formats candidate count announcements for 0, 1, and multiple results', () => {
    expect(formatCandidateCountAnnouncement(0)).toBe('No matching sources found.');
    expect(formatCandidateCountAnnouncement(1)).toBe('1 download candidate found.');
    expect(formatCandidateCountAnnouncement(5)).toBe('5 download candidates found.');
  });

  it('announces settled candidate counts through liveAnnouncer and suppresses aborted or error results', () => {
    const spy = vi.spyOn(liveAnnouncer, 'announce');

    expect(announceCandidateSearchResult(3, { aborted: false, error: null })).toBe(true);
    expect(spy).toHaveBeenCalledWith('3 download candidates found.', {
      politeness: 'polite',
      channel: WISHLIST_PICKER_SEARCH_CHANNEL
    });
    expect(liveAnnouncer.politeMessage).toBe('3 download candidates found.');

    // Aborted searches (sheet closed or superseded by a new query) must not announce stale counts.
    expect(announceCandidateSearchResult(1, { aborted: true, error: null })).toBe(false);
    expect(spy).toHaveBeenCalledTimes(1);
    expect(liveAnnouncer.politeMessage).toBe('3 download candidates found.');

    // Error responses are announced by the role="alert" banner, not a candidate count.
    expect(announceCandidateSearchResult(0, { aborted: false, error: 'Search failed' })).toBe(
      false
    );
    expect(spy).toHaveBeenCalledTimes(1);
  });
});

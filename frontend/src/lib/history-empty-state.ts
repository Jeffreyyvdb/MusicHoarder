export type HistoryRangeKey = '1' | '7' | '30' | 'custom';

export type HistoryEmptyActionId =
  | 'clear-categories'
  | 'disable-problems'
  | 'show-all-activity'
  | 'show-30-days'
  | 'reset-filters';

export type HistoryEmptyAction = {
  id: HistoryEmptyActionId;
  label: string;
};

export type HistoryEmptyStateInput = {
  problemsOnly: boolean;
  hasSelectedCategories: boolean;
  anythingInWindow: boolean;
  range: HistoryRangeKey;
};

export type HistoryEmptyState = {
  title: string;
  body: string;
  announcement: string;
  actions: HistoryEmptyAction[];
};

/**
 * Resolves the empty-state copy, polite live-region summary, and one-tap recovery actions for any
 * combination of History filters so the visual message and screen-reader announcement never drift.
 */
export function resolveHistoryEmptyState(input: HistoryEmptyStateInput): HistoryEmptyState {
  if (input.problemsOnly) {
    if (input.hasSelectedCategories && input.anythingInWindow) {
      return {
        title: 'No problems in the categories you picked',
        body: 'There are problems in other categories for this range. Show all categories or turn off Problems to see more.',
        announcement: 'No problems in the categories you picked.',
        actions: [
          { id: 'clear-categories', label: 'Show all categories' },
          { id: 'disable-problems', label: 'Turn off Problems' }
        ]
      };
    }

    return {
      title: 'Nothing went wrong in this range',
      body: 'No failed downloads, builds, lookups or syncs. Turn off Problems to see everything else.',
      announcement: 'Nothing went wrong in this range.',
      actions: [{ id: 'show-all-activity', label: 'Show all activity' }]
    };
  }

  if (input.hasSelectedCategories && input.anythingInWindow) {
    return {
      title: 'Nothing in the categories you picked',
      body: 'There is activity in this range, just not of this kind. Show all categories to see it.',
      announcement: 'Nothing in the categories you picked.',
      actions: [{ id: 'clear-categories', label: 'Show all categories' }]
    };
  }

  const actions: HistoryEmptyAction[] = [];
  if (input.range === 'custom') {
    actions.push({ id: 'reset-filters', label: 'Reset filters' });
  } else if (input.range !== '30') {
    actions.push({ id: 'show-30-days', label: 'Show last 30 days' });
  }

  return {
    title: 'Nothing happened in this range',
    body: 'History covers everything MusicHoarder does on its own — downloading, identifying, building, fetching lyrics and videos — as well as what you do by hand. Try a wider range.',
    announcement: 'Nothing happened in this range.',
    actions
  };
}

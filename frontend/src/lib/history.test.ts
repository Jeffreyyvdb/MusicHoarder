import { describe, expect, it } from 'vitest';
import {
  historyFilterSummary,
  isDefaultHistoryFilter,
  resolveHistoryEmptyState,
  type HistoryFilterState,
  type HistoryRangeKey
} from './history';

const base: HistoryFilterState = {
  range: '7',
  customFrom: '',
  customTo: '',
  problemsOnly: false,
  categories: []
};

describe('historyFilterSummary', () => {
  it('asks for the dates of a half-filled custom range', () => {
    expect(historyFilterSummary({ ...base, range: 'custom', customFrom: '2026-08-01' })).toBe(
      'Custom range'
    );
  });

  it('shows a filled custom range as two short dates', () => {
    const text = historyFilterSummary({
      ...base,
      range: 'custom',
      customFrom: '2026-08-01',
      customTo: '2026-08-12'
    });
    expect(text).toContain('–');
    expect(text).not.toContain('Custom');
  });
});

describe('isDefaultHistoryFilter', () => {
  it('is only the fresh-visit state', () => {
    expect(isDefaultHistoryFilter(base)).toBe(true);
    expect(isDefaultHistoryFilter({ ...base, range: '30' })).toBe(false);
    expect(isDefaultHistoryFilter({ ...base, problemsOnly: true })).toBe(false);
    expect(isDefaultHistoryFilter({ ...base, categories: ['sync'] })).toBe(false);
  });
});

describe('resolveHistoryEmptyState', () => {
  const ranges: HistoryRangeKey[] = ['1', '7', '30', 'custom'];

  it('shows Problems empty state with Show all activity when Problems is active and no categories are selected', () => {
    for (const anythingInWindow of [false, true]) {
      for (const range of ranges) {
        const state = resolveHistoryEmptyState({
          problemsOnly: true,
          hasSelectedCategories: false,
          anythingInWindow,
          range
        });
        expect(state.title).toBe('Nothing went wrong in this range');
        expect(state.announcement).toBe('Nothing went wrong in this range.');
        expect(state.body).not.toContain('Choose All');
        expect(state.actions).toEqual([{ id: 'show-all-activity', label: 'Show all activity' }]);
      }
    }
  });

  it('shows Problems category empty state with Show all categories and Turn off Problems when other categories have problems', () => {
    for (const range of ranges) {
      const state = resolveHistoryEmptyState({
        problemsOnly: true,
        hasSelectedCategories: true,
        anythingInWindow: true,
        range
      });
      expect(state.title).toBe('No problems in the categories you picked');
      expect(state.announcement).toBe('No problems in the categories you picked.');
      expect(state.actions).toEqual([
        { id: 'clear-categories', label: 'Show all categories' },
        { id: 'disable-problems', label: 'Turn off Problems' }
      ]);
    }
  });

  it('shows Problems empty state with Show all activity when Problems and categories are active but nothing went wrong in any category', () => {
    for (const range of ranges) {
      const state = resolveHistoryEmptyState({
        problemsOnly: true,
        hasSelectedCategories: true,
        anythingInWindow: false,
        range
      });
      expect(state.title).toBe('Nothing went wrong in this range');
      expect(state.announcement).toBe('Nothing went wrong in this range.');
      expect(state.actions).toEqual([{ id: 'show-all-activity', label: 'Show all activity' }]);
    }
  });

  it('shows category empty state with Show all categories when Problems is off, categories are selected, and activity exists', () => {
    for (const range of ranges) {
      const state = resolveHistoryEmptyState({
        problemsOnly: false,
        hasSelectedCategories: true,
        anythingInWindow: true,
        range
      });
      expect(state.title).toBe('Nothing in the categories you picked');
      expect(state.announcement).toBe('Nothing in the categories you picked.');
      expect(state.actions).toEqual([{ id: 'clear-categories', label: 'Show all categories' }]);
    }
  });

  it('offers range recovery actions when no activity exists in the range', () => {
    for (const hasSelectedCategories of [false, true]) {
      const todayState = resolveHistoryEmptyState({
        problemsOnly: false,
        hasSelectedCategories,
        anythingInWindow: false,
        range: '1'
      });
      expect(todayState.title).toBe('Nothing happened in this range');
      expect(todayState.announcement).toBe('Nothing happened in this range.');
      expect(todayState.actions).toEqual([{ id: 'show-30-days', label: 'Show last 30 days' }]);

      const sevenDayState = resolveHistoryEmptyState({
        problemsOnly: false,
        hasSelectedCategories,
        anythingInWindow: false,
        range: '7'
      });
      expect(sevenDayState.actions).toEqual([{ id: 'show-30-days', label: 'Show last 30 days' }]);

      const thirtyDayState = resolveHistoryEmptyState({
        problemsOnly: false,
        hasSelectedCategories,
        anythingInWindow: false,
        range: '30'
      });
      expect(thirtyDayState.actions).toEqual([]);

      const customState = resolveHistoryEmptyState({
        problemsOnly: false,
        hasSelectedCategories,
        anythingInWindow: false,
        range: 'custom'
      });
      expect(customState.actions).toEqual([{ id: 'reset-filters', label: 'Reset filters' }]);
    }
  });

  it('never suggests category filtering when no categories are selected', () => {
    const state = resolveHistoryEmptyState({
      problemsOnly: false,
      hasSelectedCategories: false,
      anythingInWindow: true,
      range: '7'
    });
    expect(state.title).toBe('Nothing happened in this range');
    expect(state.announcement).toBe('Nothing happened in this range.');
    expect(state.actions).toEqual([{ id: 'show-30-days', label: 'Show last 30 days' }]);
  });
});

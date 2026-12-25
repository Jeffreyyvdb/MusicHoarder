import { describe, expect, it } from 'vitest';
import { localDayKey } from './formatters';
import {
  historyFilterSummary,
  isDefaultHistoryFilter,
  resolveHistoryDateWindow,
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

describe('resolveHistoryDateWindow', () => {
  it('parses single-day custom ranges into local midnight and local end of day', () => {
    const result = resolveHistoryDateWindow({
      range: 'custom',
      customFrom: '2026-08-12',
      customTo: '2026-08-12'
    });

    expect(result.status).toBe('valid');
    if (result.status !== 'valid') return;

    const expectedFrom = new Date(2026, 7, 12, 0, 0, 0, 0);
    const expectedTo = new Date(2026, 7, 12, 23, 59, 59, 999);

    expect(result.window.from).toBe(expectedFrom.toISOString());
    expect(result.window.to).toBe(expectedTo.toISOString());
    expect(localDayKey(result.window.from)).toBe('2026-08-12');
    expect(localDayKey(result.window.to)).toBe('2026-08-12');
  });

  it('parses multi-day custom ranges in local time', () => {
    const result = resolveHistoryDateWindow({
      range: 'custom',
      customFrom: '2026-08-01',
      customTo: '2026-08-12'
    });

    expect(result.status).toBe('valid');
    if (result.status !== 'valid') return;

    expect(result.window.from).toBe(new Date(2026, 7, 1, 0, 0, 0, 0).toISOString());
    expect(result.window.to).toBe(new Date(2026, 7, 12, 23, 59, 59, 999).toISOString());
    expect(localDayKey(result.window.from)).toBe('2026-08-01');
    expect(localDayKey(result.window.to)).toBe('2026-08-12');
  });

  it('returns incomplete when either custom date is blank', () => {
    expect(resolveHistoryDateWindow({ range: 'custom', customFrom: '', customTo: '' })).toEqual({
      status: 'incomplete'
    });
    expect(
      resolveHistoryDateWindow({ range: 'custom', customFrom: '2026-08-01', customTo: '' })
    ).toEqual({ status: 'incomplete' });
    expect(
      resolveHistoryDateWindow({ range: 'custom', customFrom: '', customTo: '2026-08-12' })
    ).toEqual({ status: 'incomplete' });
    expect(
      resolveHistoryDateWindow({ range: 'custom', customFrom: '   ', customTo: '2026-08-12' })
    ).toEqual({ status: 'incomplete' });
  });

  it('returns invalid with reason reversed when start date exceeds end date', () => {
    const result = resolveHistoryDateWindow({
      range: 'custom',
      customFrom: '2026-08-15',
      customTo: '2026-08-12'
    });

    expect(result).toEqual({
      status: 'invalid',
      reason: 'reversed',
      message: 'Start date must be on or before the end date.'
    });
  });

  it('returns invalid with reason malformed for invalid date strings and calendar rollovers', () => {
    const cases: [string, string][] = [
      ['not-a-date', '2026-08-12'],
      ['2026-08-12', 'invalid'],
      ['2026-02-30', '2026-08-12'],
      ['2026-13-01', '2026-13-15'],
      ['2026-8-1', '2026-08-12']
    ];

    for (const [customFrom, customTo] of cases) {
      expect(resolveHistoryDateWindow({ range: 'custom', customFrom, customTo })).toEqual({
        status: 'invalid',
        reason: 'malformed',
        message: 'Enter valid start and end dates.'
      });
    }
  });

  it('anchors the Today preset to local midnight and multi-day presets relative to now', () => {
    const now = new Date(2026, 7, 12, 15, 30, 45, 500);

    const todayResult = resolveHistoryDateWindow({
      range: '1',
      customFrom: '',
      customTo: '',
      now
    });
    expect(todayResult.status).toBe('valid');
    if (todayResult.status === 'valid') {
      expect(todayResult.window.from).toBe(new Date(2026, 7, 12, 0, 0, 0, 0).toISOString());
      expect(todayResult.window.to).toBe(now.toISOString());
    }

    const sevenDaysResult = resolveHistoryDateWindow({
      range: '7',
      customFrom: '',
      customTo: '',
      now
    });
    expect(sevenDaysResult.status).toBe('valid');
    if (sevenDaysResult.status === 'valid') {
      const expectedFrom = new Date(now);
      expectedFrom.setDate(expectedFrom.getDate() - 7);
      expect(sevenDaysResult.window.from).toBe(expectedFrom.toISOString());
      expect(sevenDaysResult.window.to).toBe(now.toISOString());
    }
  });
});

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

  it('shows Invalid range instead of a backwards pair when custom dates are reversed', () => {
    const text = historyFilterSummary({
      ...base,
      range: 'custom',
      customFrom: '2026-08-12',
      customTo: '2026-08-01'
    });
    expect(text).toBe('Invalid range');
    expect(text).not.toContain('–');
  });

  it('shows Invalid range when a custom date is malformed', () => {
    expect(
      historyFilterSummary({
        ...base,
        range: 'custom',
        customFrom: '2026-02-30',
        customTo: '2026-08-12'
      })
    ).toBe('Invalid range');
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

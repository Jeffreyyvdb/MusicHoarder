import { describe, expect, it } from 'vitest';
import {
  addConditionToGroup,
  addSubgroupToGroup,
  changeConditionField,
  changeConditionOperator,
  countConditions,
  createDefaultSmartRules,
  formatGroupLabel,
  MAX_SMART_CONDITIONS,
  MAX_SMART_RELATIVE_DAYS,
  MAX_SMART_RULE_DEPTH,
  MAX_SMART_STRING_LENGTH,
  normalizeDraftForApi,
  removeNodeFromGroup,
  serializeRulePath,
  setGroupMatch,
  updateNodeInGroup,
  validateDraftFieldErrors,
  validateDraftRules
} from './smart-playlist-builder.ts';

describe('smart-playlist-builder', () => {
  it('builds nested all/any rule trees and normalizes them for the API', () => {
    let rules = createDefaultSmartRules();
    // Default has 1 condition (likedAtUtc isNotEmpty)
    expect(countConditions(rules.root)).toBe(1);

    // Add year >= 2010
    rules = { ...rules, root: addConditionToGroup(rules.root, [], 'year') };
    // Add nested ANY group with two genre conditions
    rules = { ...rules, root: addSubgroupToGroup(rules.root, [], 1) };
    rules = { ...rules, root: setGroupMatch(rules.root, [2], 'any') };
    rules = {
      ...rules,
      root: updateNodeInGroup(rules.root, [2], 0, {
        type: 'condition',
        field: 'genre',
        operator: 'equals',
        value: '  Rock '
      })
    };
    rules = { ...rules, root: addConditionToGroup(rules.root, [2], 'genre') };
    rules = {
      ...rules,
      root: updateNodeInGroup(rules.root, [2], 1, {
        type: 'condition',
        field: 'genre',
        operator: 'equals',
        value: 'Indie'
      })
    };

    expect(countConditions(rules.root)).toBe(4);
    expect(validateDraftRules(rules)).toBeNull();

    const normalized = normalizeDraftForApi(rules);
    expect(normalized.root.match).toBe('all');
    expect(normalized.root.rules[2]?.type).toBe('group');
    expect(normalized.root.rules[2]?.match).toBe('any');
    expect(normalized.root.rules[2]?.rules?.[0]?.value).toBe('Rock');
    expect(normalized.limit).toBe(50);
  });

  it('enforces maximum nesting depth and condition count', () => {
    let root = createDefaultSmartRules().root;
    // Depth 1 -> add depth 2 group at index 1
    root = addSubgroupToGroup(root, [], 1);
    // Depth 2 -> add depth 3 group at [1]
    root = addSubgroupToGroup(root, [1], 2);
    // Depth 3 -> attempting to add depth 4 is ignored
    const beforeDepth4 = structuredClone(root);
    root = addSubgroupToGroup(root, [1, 1], MAX_SMART_RULE_DEPTH);
    expect(root).toEqual(beforeDepth4);

    // Adding up to MAX_SMART_CONDITIONS stops at the cap
    let flatRoot = createDefaultSmartRules().root;
    for (let i = 0; i < MAX_SMART_CONDITIONS + 5; i++) {
      flatRoot = addConditionToGroup(flatRoot, [], 'likedAtUtc');
    }
    expect(countConditions(flatRoot)).toBe(MAX_SMART_CONDITIONS);
  });

  it('updates defaults cleanly when changing field or operator and keeps at least one rule per group', () => {
    const initial = createDefaultSmartRules().root;
    // Cannot remove the only rule in root
    expect(removeNodeFromGroup(initial, [], 0).rules).toHaveLength(1);

    const changedField = changeConditionField(initial.rules[0], 'playCount');
    expect(changedField.field).toBe('playCount');
    expect(changedField.operator).toBe('lt');
    expect(changedField.value).toBe(3);

    const changedOp = changeConditionOperator(initial.rules[0], 'inLastDays');
    expect(changedOp.operator).toBe('inLastDays');
    expect(changedOp.value).toBe(30);
  });

  it('rejects incomplete text values or out-of-range limits during draft validation', () => {
    const rules = createDefaultSmartRules();
    const withEmptyGenre = {
      ...rules,
      root: addConditionToGroup(rules.root, [], 'genre')
    };
    expect(validateDraftRules(withEmptyGenre)).toContain('Genre');

    const withBadLimit = { ...rules, limit: 1500 };
    expect(validateDraftRules(withBadLimit)).toContain('1000');
  });

  it('supports rating rules with 1–5 integer validation and nullable operators', () => {
    const base = createDefaultSmartRules();
    const ratingRule = changeConditionField(base.root.rules[0], 'rating');
    expect(ratingRule.field).toBe('rating');
    expect(ratingRule.operator).toBe('gte');
    expect(ratingRule.value).toBe(4);
    expect(validateDraftRules({ ...base, root: { match: 'all', rules: [ratingRule] } })).toBeNull();

    // Out-of-range values are rejected
    expect(
      validateDraftRules({
        ...base,
        root: { match: 'all', rules: [{ ...ratingRule, value: 0 }] }
      })
    ).toContain('1 to 5');
    expect(
      validateDraftRules({
        ...base,
        root: { match: 'all', rules: [{ ...ratingRule, value: 6 }] }
      })
    ).toContain('1 to 5');

    // Switching to isEmpty clears the value and validates cleanly
    const unratedRule = changeConditionOperator(ratingRule, 'isEmpty');
    expect(unratedRule.value).toBeNull();
    expect(
      validateDraftRules({ ...base, root: { match: 'all', rules: [unratedRule] } })
    ).toBeNull();
  });

  it('enforces maximum string length and relative days bounds with plain-language errors', () => {
    const base = createDefaultSmartRules();

    const exactMaxGenre = {
      ...base,
      root: {
        match: 'all' as const,
        rules: [
          {
            type: 'condition' as const,
            field: 'genre' as const,
            operator: 'contains' as const,
            value: 'a'.repeat(MAX_SMART_STRING_LENGTH)
          }
        ]
      }
    };
    expect(validateDraftRules(exactMaxGenre)).toBeNull();

    const tooLongGenre = {
      ...base,
      root: {
        match: 'all' as const,
        rules: [
          {
            type: 'condition' as const,
            field: 'genre' as const,
            operator: 'contains' as const,
            value: 'a'.repeat(MAX_SMART_STRING_LENGTH + 1)
          }
        ]
      }
    };
    const genreError = validateDraftRules(tooLongGenre);
    expect(genreError).toContain('Genre');
    expect(genreError).toContain('200');

    const exactMaxDays = {
      ...base,
      root: {
        match: 'all' as const,
        rules: [
          {
            type: 'condition' as const,
            field: 'acquiredAtUtc' as const,
            operator: 'inLastDays' as const,
            value: MAX_SMART_RELATIVE_DAYS
          }
        ]
      }
    };
    expect(validateDraftRules(exactMaxDays)).toBeNull();

    const tooManyDays = {
      ...base,
      root: {
        match: 'all' as const,
        rules: [
          {
            type: 'condition' as const,
            field: 'acquiredAtUtc' as const,
            operator: 'inLastDays' as const,
            value: MAX_SMART_RELATIVE_DAYS + 1
          }
        ]
      }
    };
    const daysError = validateDraftRules(tooManyDays);
    expect(daysError).toContain('Date added');
    expect(daysError).toContain('36,500');
    expect(daysError).not.toContain('acquiredAtUtc');
    expect(daysError).not.toContain('inLastDays');

    const blankDays = {
      ...base,
      root: {
        match: 'all' as const,
        rules: [
          {
            type: 'condition' as const,
            field: 'lastPlayedAtUtc' as const,
            operator: 'inLastDays' as const,
            value: ''
          }
        ]
      }
    };
    const blankDaysError = validateDraftRules(blankDays);
    expect(blankDaysError).toContain('Last played');
    expect(blankDaysError).toContain('36,500');
  });

  it('serializes rule paths and formats group labels concisely', () => {
    expect(serializeRulePath([])).toBe('root');
    expect(serializeRulePath([0])).toBe('0');
    expect(serializeRulePath([1, 2])).toBe('1.2');

    expect(formatGroupLabel([])).toBe('Root rules group');
    expect(formatGroupLabel([1])).toBe('Group 2');
    expect(formatGroupLabel([0, 1])).toBe('Group 1.2');
  });

  it('maps per-field validation errors across text, number, days, date, nested rules, and limit', () => {
    const valid = createDefaultSmartRules();
    expect(validateDraftFieldErrors(valid)).toEqual({
      summary: null,
      fields: {}
    });

    const invalid = {
      ...valid,
      limit: 1500,
      root: {
        match: 'all' as const,
        rules: [
          // 0: empty text
          {
            type: 'condition' as const,
            field: 'genre' as const,
            operator: 'contains' as const,
            value: '   '
          },
          // 1: negative number
          {
            type: 'condition' as const,
            field: 'year' as const,
            operator: 'gte' as const,
            value: -5
          },
          // 2: non-positive days
          {
            type: 'condition' as const,
            field: 'lastPlayedAtUtc' as const,
            operator: 'inLastDays' as const,
            value: 0
          },
          // 3: nested group with invalid date and valid condition
          {
            type: 'group' as const,
            match: 'any' as const,
            rules: [
              {
                type: 'condition' as const,
                field: 'acquiredAtUtc' as const,
                operator: 'after' as const,
                value: 'not-a-date'
              },
              {
                type: 'condition' as const,
                field: 'artist' as const,
                operator: 'equals' as const,
                value: 'Radiohead'
              }
            ]
          }
        ]
      }
    };

    const result = validateDraftFieldErrors(invalid);
    expect(result.summary).toBe('Track limit must be between 1 and 1000.');
    expect(result.limit).toBe('Track limit must be between 1 and 1000.');
    expect(result.fields).toEqual({
      '0': 'Enter a value for Genre.',
      '1': 'Enter a whole number for Year.',
      '2': 'Enter between 1 and 36,500 days for Last played.',
      '3.0': 'Choose a date for Date added.'
    });
    expect(validateDraftRules(invalid)).toBe(result.summary);
  });
});

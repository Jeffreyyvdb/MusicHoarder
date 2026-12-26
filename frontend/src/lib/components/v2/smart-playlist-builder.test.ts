import { describe, expect, it } from 'vitest';
import {
  addConditionToGroup,
  addSubgroupToGroup,
  changeConditionField,
  changeConditionOperator,
  countConditions,
  createDefaultSmartRules,
  MAX_SMART_CONDITIONS,
  MAX_SMART_RELATIVE_DAYS,
  MAX_SMART_RULE_DEPTH,
  MAX_SMART_STRING_LENGTH,
  normalizeDraftForApi,
  removeNodeFromGroup,
  setGroupMatch,
  updateNodeInGroup,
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
});

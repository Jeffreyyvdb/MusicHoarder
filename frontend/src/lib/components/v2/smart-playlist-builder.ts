import type {
  SmartPlaylistRules,
  SmartRuleField,
  SmartRuleGroup,
  SmartRuleMatch,
  SmartRuleNode,
  SmartRuleOperator,
  SmartRuleSortDirection
} from '#lib/api/playlists.ts';
import {
  captureFocusHandoff,
  captureListRemovalHandoff,
  resolveFocusTarget,
  type FocusContainer
} from '#lib/focus-handoff.ts';
import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

export const MAX_SMART_RULE_DEPTH = 3;
export const MAX_SMART_CONDITIONS = 25;
export const MAX_SMART_RESULT_LIMIT = 1000;
export const MAX_SMART_STRING_LENGTH = 200;
export const MAX_SMART_RELATIVE_DAYS = 36_500;

export type SmartFieldKind = 'string' | 'number' | 'date';

export interface SmartFieldDefinition {
  value: SmartRuleField;
  label: string;
  kind: SmartFieldKind;
  nullable: boolean;
  defaultOperator: SmartRuleOperator;
  defaultValue: string | number | null;
  placeholder?: string;
}

export interface SmartOperatorDefinition {
  value: SmartRuleOperator;
  label: string;
  needsValue: boolean;
  valueMode?: 'text' | 'number' | 'date' | 'days';
}

export const SMART_FIELDS: readonly SmartFieldDefinition[] = [
  {
    value: 'genre',
    label: 'Genre',
    kind: 'string',
    nullable: true,
    defaultOperator: 'contains',
    defaultValue: '',
    placeholder: 'e.g. Rock'
  },
  {
    value: 'artist',
    label: 'Artist',
    kind: 'string',
    nullable: true,
    defaultOperator: 'contains',
    defaultValue: '',
    placeholder: 'e.g. Radiohead'
  },
  {
    value: 'album',
    label: 'Album',
    kind: 'string',
    nullable: true,
    defaultOperator: 'contains',
    defaultValue: '',
    placeholder: 'e.g. In Rainbows'
  },
  {
    value: 'title',
    label: 'Title',
    kind: 'string',
    nullable: true,
    defaultOperator: 'contains',
    defaultValue: '',
    placeholder: 'Track title'
  },
  {
    value: 'year',
    label: 'Year',
    kind: 'number',
    nullable: true,
    defaultOperator: 'gte',
    defaultValue: 2010,
    placeholder: '2010'
  },
  {
    value: 'durationSeconds',
    label: 'Duration (sec)',
    kind: 'number',
    nullable: true,
    defaultOperator: 'gte',
    defaultValue: 180,
    placeholder: '180'
  },
  {
    value: 'likedAtUtc',
    label: 'Favourite',
    kind: 'date',
    nullable: true,
    defaultOperator: 'isNotEmpty',
    defaultValue: null
  },
  {
    value: 'rating',
    label: 'Rating',
    kind: 'number',
    nullable: true,
    defaultOperator: 'gte',
    defaultValue: 4,
    placeholder: '1–5'
  },
  {
    value: 'playCount',
    label: 'Play count',
    kind: 'number',
    nullable: false,
    defaultOperator: 'lt',
    defaultValue: 3,
    placeholder: '3'
  },
  {
    value: 'lastPlayedAtUtc',
    label: 'Last played',
    kind: 'date',
    nullable: true,
    defaultOperator: 'inLastDays',
    defaultValue: 30,
    placeholder: '30'
  },
  {
    value: 'acquiredAtUtc',
    label: 'Date added',
    kind: 'date',
    nullable: true,
    defaultOperator: 'inLastDays',
    defaultValue: 30,
    placeholder: '30'
  },
  {
    value: 'indexedAtUtc',
    label: 'Date indexed',
    kind: 'date',
    nullable: false,
    defaultOperator: 'inLastDays',
    defaultValue: 30,
    placeholder: '30'
  }
];

const FIELD_MAP = new Map<SmartRuleField, SmartFieldDefinition>(
  SMART_FIELDS.map((field) => [field.value, field])
);

const STRING_OPERATORS: readonly SmartOperatorDefinition[] = [
  { value: 'contains', label: 'contains', needsValue: true, valueMode: 'text' },
  { value: 'notContains', label: 'does not contain', needsValue: true, valueMode: 'text' },
  { value: 'equals', label: 'is', needsValue: true, valueMode: 'text' },
  { value: 'notEquals', label: 'is not', needsValue: true, valueMode: 'text' },
  { value: 'startsWith', label: 'starts with', needsValue: true, valueMode: 'text' },
  { value: 'endsWith', label: 'ends with', needsValue: true, valueMode: 'text' },
  { value: 'isNotEmpty', label: 'is set', needsValue: false },
  { value: 'isEmpty', label: 'is empty', needsValue: false }
];

const NUMBER_OPERATORS: readonly SmartOperatorDefinition[] = [
  { value: 'eq', label: 'is', needsValue: true, valueMode: 'number' },
  { value: 'neq', label: 'is not', needsValue: true, valueMode: 'number' },
  { value: 'gte', label: 'is at least', needsValue: true, valueMode: 'number' },
  { value: 'gt', label: 'is greater than', needsValue: true, valueMode: 'number' },
  { value: 'lte', label: 'is at most', needsValue: true, valueMode: 'number' },
  { value: 'lt', label: 'is less than', needsValue: true, valueMode: 'number' },
  { value: 'isNotEmpty', label: 'is set', needsValue: false },
  { value: 'isEmpty', label: 'is empty', needsValue: false }
];

const DATE_OPERATORS: readonly SmartOperatorDefinition[] = [
  { value: 'isNotEmpty', label: 'is set', needsValue: false },
  { value: 'isEmpty', label: 'is not set', needsValue: false },
  { value: 'inLastDays', label: 'in the last (days)', needsValue: true, valueMode: 'days' },
  { value: 'notInLastDays', label: 'not in the last (days)', needsValue: true, valueMode: 'days' },
  { value: 'after', label: 'after date', needsValue: true, valueMode: 'date' },
  { value: 'before', label: 'before date', needsValue: true, valueMode: 'date' }
];

const LIKED_OPERATORS: readonly SmartOperatorDefinition[] = [
  { value: 'isNotEmpty', label: 'is liked', needsValue: false },
  { value: 'isEmpty', label: 'is not liked', needsValue: false },
  { value: 'inLastDays', label: 'liked in last (days)', needsValue: true, valueMode: 'days' },
  {
    value: 'notInLastDays',
    label: 'not liked in last (days)',
    needsValue: true,
    valueMode: 'days'
  },
  { value: 'after', label: 'liked after', needsValue: true, valueMode: 'date' },
  { value: 'before', label: 'liked before', needsValue: true, valueMode: 'date' }
];

export function fieldDefinition(field: SmartRuleField): SmartFieldDefinition {
  return FIELD_MAP.get(field) ?? SMART_FIELDS[0];
}

export function operatorsForField(field: SmartRuleField): readonly SmartOperatorDefinition[] {
  if (field === 'likedAtUtc') return LIKED_OPERATORS;
  const def = fieldDefinition(field);
  const list =
    def.kind === 'string'
      ? STRING_OPERATORS
      : def.kind === 'number'
        ? NUMBER_OPERATORS
        : DATE_OPERATORS;
  return def.nullable
    ? list
    : list.filter((op) => op.value !== 'isEmpty' && op.value !== 'isNotEmpty');
}

export function operatorDefinition(
  field: SmartRuleField,
  operator: SmartRuleOperator
): SmartOperatorDefinition {
  const ops = operatorsForField(field);
  return ops.find((op) => op.value === operator) ?? ops[0];
}

export function createDefaultCondition(field: SmartRuleField = 'genre'): SmartRuleNode {
  const def = fieldDefinition(field);
  return {
    type: 'condition',
    field: def.value,
    operator: def.defaultOperator,
    value: def.defaultValue
  };
}

export function createDefaultGroup(match: SmartRuleMatch = 'any'): SmartRuleNode {
  return {
    type: 'group',
    match,
    rules: [createDefaultCondition('genre')]
  };
}

export function createDefaultSmartRules(): SmartPlaylistRules {
  return {
    root: {
      match: 'all',
      rules: [createDefaultCondition('likedAtUtc')]
    },
    sortBy: 'lastPlayedAtUtc',
    sortDirection: 'desc',
    limit: 50
  };
}

export function countConditions(group: Pick<SmartRuleGroup, 'rules'>): number {
  let count = 0;
  for (const node of group.rules) {
    count += node.type === 'group' ? countConditions({ rules: node.rules ?? [] }) : 1;
  }
  return count;
}

export function updateGroupAtPath(
  root: SmartRuleGroup,
  path: readonly number[],
  updater: (group: SmartRuleGroup) => SmartRuleGroup
): SmartRuleGroup {
  if (path.length === 0) return updater(root);
  const [index, ...rest] = path;
  const target = root.rules[index];
  if (!target || target.type !== 'group') return root;
  const updatedChild = updateGroupAtPath(
    { match: target.match ?? 'all', rules: target.rules ?? [] },
    rest,
    updater
  );
  const nextRules = root.rules.map((node, i) =>
    i === index
      ? {
          type: 'group' as const,
          match: updatedChild.match,
          rules: updatedChild.rules
        }
      : node
  );
  return { ...root, rules: nextRules };
}

export function setGroupMatch(
  root: SmartRuleGroup,
  path: readonly number[],
  match: SmartRuleMatch
): SmartRuleGroup {
  return updateGroupAtPath(root, path, (group) => ({ ...group, match }));
}

export function addConditionToGroup(
  root: SmartRuleGroup,
  path: readonly number[],
  field: SmartRuleField = 'genre'
): SmartRuleGroup {
  if (countConditions(root) >= MAX_SMART_CONDITIONS) return root;
  return updateGroupAtPath(root, path, (group) => ({
    ...group,
    rules: [...group.rules, createDefaultCondition(field)]
  }));
}

export function addSubgroupToGroup(
  root: SmartRuleGroup,
  path: readonly number[],
  currentDepth: number
): SmartRuleGroup {
  if (currentDepth >= MAX_SMART_RULE_DEPTH) return root;
  if (countConditions(root) >= MAX_SMART_CONDITIONS) return root;
  return updateGroupAtPath(root, path, (group) => ({
    ...group,
    rules: [...group.rules, createDefaultGroup(group.match === 'all' ? 'any' : 'all')]
  }));
}

export function updateNodeInGroup(
  root: SmartRuleGroup,
  path: readonly number[],
  nodeIndex: number,
  nextNode: SmartRuleNode
): SmartRuleGroup {
  return updateGroupAtPath(root, path, (group) => ({
    ...group,
    rules: group.rules.map((node, i) => (i === nodeIndex ? nextNode : node))
  }));
}

export function removeNodeFromGroup(
  root: SmartRuleGroup,
  path: readonly number[],
  nodeIndex: number
): SmartRuleGroup {
  return updateGroupAtPath(root, path, (group) => {
    if (group.rules.length <= 1) return group;
    return {
      ...group,
      rules: group.rules.filter((_, i) => i !== nodeIndex)
    };
  });
}

export function changeConditionField(
  node: SmartRuleNode,
  nextField: SmartRuleField
): SmartRuleNode {
  const def = fieldDefinition(nextField);
  return {
    ...node,
    type: 'condition',
    field: def.value,
    operator: def.defaultOperator,
    value: def.defaultValue
  };
}

export function changeConditionOperator(
  node: SmartRuleNode,
  nextOperator: SmartRuleOperator
): SmartRuleNode {
  const field = node.field ?? 'genre';
  const opDef = operatorDefinition(field, nextOperator);
  let nextValue: string | number | null = node.value ?? null;
  if (!opDef.needsValue) {
    nextValue = null;
  } else if (opDef.valueMode === 'days') {
    nextValue = typeof nextValue === 'number' && nextValue > 0 ? nextValue : 30;
  } else if (opDef.valueMode === 'number') {
    if (field === 'rating') {
      nextValue = typeof nextValue === 'number' && nextValue >= 1 && nextValue <= 5 ? nextValue : 4;
    } else {
      nextValue = typeof nextValue === 'number' ? nextValue : 0;
    }
  } else if (opDef.valueMode === 'date') {
    nextValue =
      typeof nextValue === 'string' && /^\d{4}-\d{2}-\d{2}/.test(nextValue)
        ? nextValue.slice(0, 10)
        : new Date().toISOString().slice(0, 10);
  } else {
    nextValue = typeof nextValue === 'string' ? nextValue : '';
  }

  return {
    ...node,
    type: 'condition',
    field,
    operator: nextOperator,
    value: nextValue
  };
}

export function serializeRulePath(path: readonly number[]): string {
  return path.length === 0 ? 'root' : path.join('.');
}

export function formatGroupLabel(path: readonly number[]): string {
  return path.length === 0 ? 'Root rules group' : `Group ${path.map((idx) => idx + 1).join('.')}`;
}

export interface SmartDraftValidationErrors {
  /** First actionable summary error (matches `validateDraftRules`), or `null` when ready. */
  summary: string | null;
  /** Error message for the track limit input when invalid. */
  limit?: string;
  /** Per-condition error messages keyed by `serializeRulePath(path)`. */
  fields: Record<string, string>;
}

function validateConditionNode(node: SmartRuleNode): string | null {
  const field = node.field ?? 'genre';
  const op = node.operator ?? fieldDefinition(field).defaultOperator;
  const opDef = operatorDefinition(field, op);
  if (!opDef.needsValue) return null;
  if (opDef.valueMode === 'text') {
    if (typeof node.value !== 'string' || node.value.trim().length === 0) {
      return `Enter a value for ${fieldDefinition(field).label}.`;
    }
    if (node.value.trim().length > MAX_SMART_STRING_LENGTH) {
      return `${fieldDefinition(field).label} must be ${MAX_SMART_STRING_LENGTH} characters or fewer.`;
    }
  } else if (opDef.valueMode === 'number') {
    // An emptied field is null or '', and Number() makes 0 of both.
    const blank = node.value == null || String(node.value).trim() === '';
    const n = blank ? NaN : Number(node.value);
    if (field === 'rating') {
      if (!Number.isInteger(n) || n < 1 || n > 5) {
        return 'Enter a rating from 1 to 5.';
      }
    } else if (!Number.isInteger(n) || n < 0) {
      return `Enter a whole number for ${fieldDefinition(field).label}.`;
    }
  } else if (opDef.valueMode === 'days') {
    const blank = node.value == null || String(node.value).trim() === '';
    const n = blank ? NaN : Number(node.value);
    if (!Number.isInteger(n) || n < 1 || n > MAX_SMART_RELATIVE_DAYS) {
      return `Enter between 1 and ${MAX_SMART_RELATIVE_DAYS.toLocaleString('en-US')} days for ${fieldDefinition(field).label}.`;
    }
  } else if (opDef.valueMode === 'date') {
    if (typeof node.value !== 'string' || !/^\d{4}-\d{2}-\d{2}/.test(node.value.trim())) {
      return `Choose a date for ${fieldDefinition(field).label}.`;
    }
  }
  return null;
}

/**
 * Checks whether the current rules draft is complete enough to send to the server preview/save
 * endpoint. Returns an actionable reason string when incomplete, or `null` when ready.
 */
export function validateDraftRules(rules: SmartPlaylistRules): string | null {
  return validateDraftFieldErrors(rules).summary;
}

/**
 * Maps every invalid condition path (serialized via `serializeRulePath`) and an invalid `limit`
 * field to its actionable error message, alongside the first summary error.
 */
export function validateDraftFieldErrors(rules: SmartPlaylistRules): SmartDraftValidationErrors {
  let summary: string | null = null;
  let limit: string | undefined;
  const fields: Record<string, string> = {};

  const recordSummary = (msg: string) => {
    if (summary === null) summary = msg;
  };

  const total = countConditions(rules.root);
  if (total === 0) recordSummary('Add at least one rule.');
  if (total > MAX_SMART_CONDITIONS) {
    recordSummary(`At most ${MAX_SMART_CONDITIONS} conditions are allowed.`);
  }
  if (
    rules.limit != null &&
    (!Number.isInteger(rules.limit) || rules.limit < 1 || rules.limit > MAX_SMART_RESULT_LIMIT)
  ) {
    limit = `Track limit must be between 1 and ${MAX_SMART_RESULT_LIMIT}.`;
    recordSummary(limit);
  }

  collectGroupValidationErrors(rules.root, [], 1, fields, recordSummary);

  return limit !== undefined ? { summary, limit, fields } : { summary, fields };
}

function collectGroupValidationErrors(
  group: SmartRuleGroup,
  path: readonly number[],
  depth: number,
  fields: Record<string, string>,
  recordSummary: (msg: string) => void
): void {
  if (depth > MAX_SMART_RULE_DEPTH) {
    recordSummary(`Groups can be nested at most ${MAX_SMART_RULE_DEPTH} levels deep.`);
    return;
  }
  if (group.rules.length === 0) {
    recordSummary('Each group needs at least one rule.');
    return;
  }
  for (let idx = 0; idx < group.rules.length; idx++) {
    const node = group.rules[idx];
    const childPath = [...path, idx];
    if (node.type === 'group') {
      collectGroupValidationErrors(
        { match: node.match ?? 'all', rules: node.rules ?? [] },
        childPath,
        depth + 1,
        fields,
        recordSummary
      );
      continue;
    }
    const err = validateConditionNode(node);
    if (err) {
      fields[serializeRulePath(childPath)] = err;
      recordSummary(err);
    }
  }
}

export interface SmartBuilderElementLookup {
  getGroupContainer(groupKey: string): FocusContainer;
  getGroupMatchSelect(groupKey: string): HTMLElement | null | undefined;
  getRuleFieldSelect(nodeKey: string): HTMLElement | null | undefined;
  getRemoveButton(nodeKey: string): HTMLElement | null | undefined;
  getAddButton?(groupKey: string, kind: 'rule' | 'group'): HTMLElement | null | undefined;
}

export function resolvePrimaryNodeControl(
  lookup: SmartBuilderElementLookup,
  nodeKey: string
): HTMLElement | null {
  return resolveFocusTarget([
    () => lookup.getRuleFieldSelect(nodeKey),
    () => lookup.getGroupMatchSelect(nodeKey)
  ]);
}

/**
 * Captures keyboard focus before removing `removedIndex` from the group at `path` and returns a
 * `complete()` callback to run after mutating state. Hands focus to the next remaining sibling
 * control, then the previous sibling, then the parent group match `<select>`. When dropping from
 * 2 items to 1 unmounts all delete buttons, focus falls through to the remaining rule's field
 * `<select>` (or remaining subgroup's match `<select>`).
 */
export function prepareNodeRemovalFocusHandoff(
  lookup: SmartBuilderElementLookup,
  path: readonly number[],
  itemCount: number,
  removedIndex: number
) {
  const parentKey = serializeRulePath(path);
  const keys = Array.from({ length: itemCount }, (_, idx) => idx);
  return captureListRemovalHandoff({
    containers: lookup.getGroupContainer(parentKey),
    keys,
    removedIndex,
    resolveItem: (key) => {
      const postIndex = key > removedIndex ? key - 1 : key;
      const targetKey = serializeRulePath([...path, postIndex]);
      return resolveFocusTarget([
        () => lookup.getRemoveButton(targetKey),
        () => resolvePrimaryNodeControl(lookup, targetKey)
      ]);
    },
    fallbacks: [() => lookup.getGroupMatchSelect(parentKey)]
  });
}

/**
 * Captures keyboard focus before adding a rule or subgroup at `path`. When the addition reaches
 * `MAX_SMART_CONDITIONS` and disables the add button, calling `completeIfLimitReached(nextTotal)`
 * announces the condition limit and moves focus after `tick()` to the newly added rule's field
 * `<select>` or subgroup's match `<select>`.
 */
export function prepareAddNodeFocusHandoff(
  lookup: SmartBuilderElementLookup,
  path: readonly number[],
  nextIndex: number,
  kind: 'rule' | 'group'
) {
  const groupKey = serializeRulePath(path);
  const newNodeKey = serializeRulePath([...path, nextIndex]);
  const addButton = lookup.getAddButton?.(groupKey, kind);
  const handoff = captureFocusHandoff([addButton, lookup.getGroupContainer(groupKey)]);

  return {
    completeIfLimitReached(nextTotalConditions: number): Promise<HTMLElement | null> | null {
      if (nextTotalConditions < MAX_SMART_CONDITIONS) return null;
      liveAnnouncer.announce(
        `Condition limit reached (${MAX_SMART_CONDITIONS} of ${MAX_SMART_CONDITIONS} conditions).`,
        { channel: 'smart-playlist-builder' }
      );
      return handoff.moveAfterTick([
        () =>
          kind === 'group'
            ? lookup.getGroupMatchSelect(newNodeKey)
            : resolvePrimaryNodeControl(lookup, newNodeKey),
        () => lookup.getGroupMatchSelect(groupKey)
      ]);
    }
  };
}

export function normalizeDraftForApi(rules: SmartPlaylistRules): SmartPlaylistRules {
  const sortBy: SmartRuleField = rules.sortBy ?? 'acquiredAtUtc';
  const sortDirection: SmartRuleSortDirection = rules.sortDirection ?? 'desc';
  const limit = rules.limit == null ? null : Math.trunc(rules.limit);
  return {
    root: normalizeGroupForApi(rules.root),
    sortBy,
    sortDirection,
    limit
  };
}

function normalizeGroupForApi(group: SmartRuleGroup): SmartRuleGroup {
  return {
    match: group.match,
    rules: group.rules.map((node): SmartRuleNode => {
      if (node.type === 'group') {
        const normalized = normalizeGroupForApi({
          match: node.match ?? 'all',
          rules: node.rules ?? []
        });
        return {
          type: 'group',
          match: normalized.match,
          rules: normalized.rules
        };
      }
      const field = node.field ?? 'genre';
      const op = node.operator ?? fieldDefinition(field).defaultOperator;
      const opDef = operatorDefinition(field, op);
      if (!opDef.needsValue) {
        return { type: 'condition', field, operator: op };
      }
      if (opDef.valueMode === 'number' || opDef.valueMode === 'days') {
        const parsed = typeof node.value === 'number' ? node.value : Number(node.value);
        return { type: 'condition', field, operator: op, value: Math.trunc(parsed) };
      }
      return {
        type: 'condition',
        field,
        operator: op,
        value: typeof node.value === 'string' ? node.value.trim() : String(node.value ?? '')
      };
    })
  };
}

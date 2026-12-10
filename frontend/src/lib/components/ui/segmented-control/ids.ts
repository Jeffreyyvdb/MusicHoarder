export type SegmentedTabpanelProps = {
  role: 'tabpanel';
  id: string;
  'aria-labelledby': string;
};

/** Deterministic ID for a tab button rendered by `SegmentedControl` or `SectionTabsV2`. */
export function segmentedTabId(prefix: string, value: string): string {
  return `${prefix}-tab-${value}`;
}

/** Deterministic ID for the `role="tabpanel"` controlled by a tab button. */
export function segmentedPanelId(prefix: string, value: string): string {
  return `${prefix}-panel-${value}`;
}

/**
 * Accessibility attributes for a single-panel `role="tabpanel"` container paired with a
 * `SegmentedControl` or `PageToolbarV2` using the same `prefix` and active `value`.
 */
export function tabpanelProps(prefix: string, value: string): SegmentedTabpanelProps {
  return {
    role: 'tabpanel',
    id: segmentedPanelId(prefix, value),
    'aria-labelledby': segmentedTabId(prefix, value)
  };
}

/**
 * Returns a development warning when a `role="tablist"` control has no `idPrefix` and not all
 * items supply an explicit `controls` IDREF.
 */
export function findTablistWiringWarning(
  label: string,
  role: 'radiogroup' | 'tablist',
  items: readonly { controls?: string }[],
  idPrefix?: string
): string | null {
  if (role !== 'tablist' || items.length <= 1) return null;
  if (idPrefix || items.every((item) => Boolean(item.controls))) return null;
  return `SegmentedControl "${label}": role="tablist" requires idPrefix or per-item controls so tabs link to a role="tabpanel".`;
}

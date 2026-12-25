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

const KEY_STEPS: Record<string, number> = {
  ArrowRight: 1,
  ArrowDown: 1,
  ArrowLeft: -1,
  ArrowUp: -1
};

/**
 * Resolves the next enabled segment index for Arrow, Home, and End keys, or returns -1 when
 * disabled, the key is unhandled, or no enabled target exists.
 */
export function resolveSegmentedKeyTarget(
  key: string,
  selectedIndex: number,
  items: readonly { value: string; disabled?: boolean }[],
  disabled = false
): number {
  if (disabled) return -1;
  const n = items.length;
  const enabled = (i: number) => !items[i]?.disabled;
  const step = KEY_STEPS[key] ?? 0;
  if (step !== 0) {
    const from = Math.max(0, selectedIndex);
    for (let i = 1; i <= n; i++) {
      const candidate = (((from + step * i) % n) + n) % n;
      if (enabled(candidate)) return candidate;
    }
    return -1;
  }
  if (key === 'Home') {
    for (let i = 0; i < n; i++) if (enabled(i)) return i;
    return -1;
  }
  if (key === 'End') {
    for (let i = n - 1; i >= 0; i--) if (enabled(i)) return i;
    return -1;
  }
  return -1;
}

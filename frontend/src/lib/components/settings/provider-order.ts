import type { ProviderCategoryDto, ProviderModuleDto } from '#lib/api-client.ts';

export interface SplitCategoryProviders {
  orderable: ProviderModuleDto[];
  fixed: ProviderModuleDto[];
}

/** Splits a category's providers into those participating in fallback ordering and fixed toggles. */
export function splitCategoryProviders(category: ProviderCategoryDto): SplitCategoryProviders {
  if (!category.supportsOrdering) {
    return { orderable: [], fixed: category.providers };
  }
  const orderable: ProviderModuleDto[] = [];
  const fixed: ProviderModuleDto[] = [];
  for (const p of category.providers) {
    if (p.supportsOrdering) orderable.push(p);
    else fixed.push(p);
  }
  return { orderable, fixed };
}

/** True when a category has at least two orderable providers that can be rearranged. */
export function canReorderCategory(category: ProviderCategoryDto): boolean {
  return splitCategoryProviders(category).orderable.length > 1;
}

/**
 * Moves an element from `fromIndex` to `toIndex`, returning a fresh array or `null` if the move is
 * a no-op or out of bounds.
 */
export function reorderList<T>(
  items: readonly T[],
  fromIndex: number,
  toIndex: number
): T[] | null {
  if (fromIndex < 0 || fromIndex >= items.length) return null;
  if (toIndex < 0 || toIndex >= items.length) return null;
  if (fromIndex === toIndex) return null;
  const next = [...items];
  const [moved] = next.splice(fromIndex, 1);
  next.splice(toIndex, 0, moved);
  return next;
}

/**
 * Applies a new priority order (by provider id) to the orderable subset of a category, keeping any
 * non-orderable providers in place after them.
 */
export function applyOrderToCategory(
  category: ProviderCategoryDto,
  orderedIds: readonly string[]
): ProviderCategoryDto {
  const { orderable, fixed } = splitCategoryProviders(category);
  const byId = new Map(orderable.map((p) => [p.id, p]));
  const placed: ProviderModuleDto[] = [];
  const seen = new Set<string>();

  for (const id of orderedIds) {
    const item = byId.get(id);
    if (item && !seen.has(id)) {
      placed.push(item);
      seen.add(id);
    }
  }
  for (const item of orderable) {
    if (!seen.has(item.id)) placed.push(item);
  }

  const renumbered = placed.map((p, idx) => {
    const priority = (idx + 1) * 100;
    return {
      ...p,
      priority,
      priorityOverridden: priority !== p.defaultPriority || p.priorityOverridden
    };
  });

  return {
    ...category,
    providers: [...renumbered, ...fixed]
  };
}

/** Optimistically updates one provider's enabled state inside the catalog. */
export function applyToggleToCatalog(
  categories: readonly ProviderCategoryDto[],
  moduleId: string,
  enabled: boolean
): ProviderCategoryDto[] {
  return categories.map((cat) => {
    if (!cat.providers.some((p) => p.id === moduleId)) return cat;
    return {
      ...cat,
      providers: cat.providers.map((p) =>
        p.id === moduleId ? { ...p, enabled, enabledOverridden: true } : p
      )
    };
  });
}

/** Replaces a single confirmed module returned by PUT /api/settings/providers/{id}. */
export function replaceModuleInCatalog(
  categories: readonly ProviderCategoryDto[],
  updated: ProviderModuleDto
): ProviderCategoryDto[] {
  return categories.map((cat) => {
    if (cat.id !== updated.category) return cat;
    return {
      ...cat,
      providers: cat.providers.map((p) => (p.id === updated.id ? updated : p))
    };
  });
}

/** Replaces one confirmed category returned by reorder or reset endpoints. */
export function replaceCategoryInCatalog(
  categories: readonly ProviderCategoryDto[],
  updated: ProviderCategoryDto
): ProviderCategoryDto[] {
  return categories.map((cat) => (cat.id === updated.id ? updated : cat));
}

/** True when any provider in the category has a runtime toggle or priority override. */
export function categoryHasOverrides(category: ProviderCategoryDto): boolean {
  return category.providers.some((p) => p.enabledOverridden || p.priorityOverridden);
}

/** Counts enabled and total provider modules across all categories. */
export function countEnabledProviders(categories: readonly ProviderCategoryDto[]): {
  enabled: number;
  total: number;
} {
  let enabled = 0;
  let total = 0;
  for (const cat of categories) {
    for (const p of cat.providers) {
      total += 1;
      if (p.enabled) enabled += 1;
    }
  }
  return { enabled, total };
}

/** Element-wise equality for priority-order arrays (used with createOptimisticCommitter). */
export function sameOrder(a: readonly string[], b: readonly string[]): boolean {
  if (a.length !== b.length) return false;
  for (let i = 0; i < a.length; i += 1) {
    if (a[i] !== b[i]) return false;
  }
  return true;
}

export interface ProviderConfigureLink {
  href: string;
  label: string;
}

/**
 * Resolves an inline "Configure" link for an unconfigured provider readiness note.
 * Non-admin and demo users never receive links to admin-only settings tabs.
 */
export function resolveConfigureLink(
  configureHref: string | null | undefined,
  opts: { admin: boolean; demo: boolean }
): ProviderConfigureLink | null {
  if (!configureHref || opts.demo || !opts.admin) return null;
  const trimmed = configureHref.trim();
  if (!trimmed.startsWith('/settings')) return null;

  let tab: string | null = null;
  try {
    tab = new URL(trimmed, 'http://localhost').searchParams.get('tab');
  } catch {
    return null;
  }

  if (tab === 'instance') {
    return { href: trimmed, label: 'Configure in Keys and integrations →' };
  }
  if (tab === 'sources') {
    return { href: trimmed, label: 'Configure in Sources →' };
  }
  return { href: trimmed, label: 'Configure →' };
}

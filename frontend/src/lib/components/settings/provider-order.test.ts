import { describe, expect, it } from 'vitest';
import type { ProviderCategoryDto, ProviderModuleDto } from '#lib/api-client.ts';
import {
  applyOrderToCategory,
  applyToggleToCatalog,
  canReorderCategory,
  categoryHasOverrides,
  countEnabledProviders,
  reorderList,
  replaceCategoryInCatalog,
  replaceModuleInCatalog,
  resolveConfigureLink,
  sameOrder,
  splitCategoryProviders
} from './provider-order.ts';

function makeModule(overrides: Partial<ProviderModuleDto> = {}): ProviderModuleDto {
  return {
    id: 'cover:spotify',
    category: 'album-cover',
    displayName: 'Spotify',
    description: 'Official album artwork from Spotify.',
    enabled: true,
    defaultEnabled: true,
    enabledOverridden: false,
    priority: 100,
    defaultPriority: 100,
    priorityOverridden: false,
    supportsOrdering: true,
    ready: true,
    readinessReason: null,
    updatedAtUtc: null,
    ...overrides
  };
}

function makeCategory(overrides: Partial<ProviderCategoryDto> = {}): ProviderCategoryDto {
  return {
    id: 'album-cover',
    label: 'Album covers',
    description: 'External artwork sources.',
    supportsOrdering: true,
    providers: [
      makeModule({
        id: 'cover:spotify',
        displayName: 'Spotify',
        priority: 100,
        defaultPriority: 100
      }),
      makeModule({
        id: 'cover:caa',
        displayName: 'Cover Art Archive',
        priority: 200,
        defaultPriority: 200
      }),
      makeModule({ id: 'cover:deezer', displayName: 'Deezer', priority: 300, defaultPriority: 300 })
    ],
    ...overrides
  };
}

describe('provider-order', () => {
  it('splits mixed categories into orderable and fixed providers', () => {
    const lyrics = makeCategory({
      id: 'lyrics',
      label: 'Lyrics',
      supportsOrdering: true,
      providers: [
        makeModule({
          id: 'lyrics:lrclib',
          category: 'lyrics',
          supportsOrdering: true,
          priority: 100
        }),
        makeModule({
          id: 'lyrics:genius',
          category: 'lyrics',
          supportsOrdering: true,
          priority: 200
        }),
        makeModule({
          id: 'lyrics:ai-transcription',
          category: 'lyrics',
          supportsOrdering: false,
          priority: 300
        })
      ]
    });

    const split = splitCategoryProviders(lyrics);
    expect(split.orderable.map((p) => p.id)).toEqual(['lyrics:lrclib', 'lyrics:genius']);
    expect(split.fixed.map((p) => p.id)).toEqual(['lyrics:ai-transcription']);
    expect(canReorderCategory(lyrics)).toBe(true);
  });

  it('disables reordering when category does not support ordering or has <2 orderable providers', () => {
    expect(canReorderCategory(makeCategory({ supportsOrdering: false }))).toBe(false);
    expect(
      canReorderCategory(
        makeCategory({
          providers: [makeModule({ id: 'cover:spotify', supportsOrdering: true })]
        })
      )
    ).toBe(false);
  });

  it('reorders lists cleanly and returns null on no-ops or invalid bounds', () => {
    expect(reorderList(['a', 'b', 'c'], 0, 2)).toEqual(['b', 'c', 'a']);
    expect(reorderList(['a', 'b', 'c'], 2, 1)).toEqual(['a', 'c', 'b']);
    expect(reorderList(['a', 'b', 'c'], 1, 1)).toBeNull();
    expect(reorderList(['a', 'b', 'c'], -1, 1)).toBeNull();
    expect(reorderList(['a', 'b', 'c'], 0, 3)).toBeNull();
  });

  it('applies a new order while keeping fixed modules at the end', () => {
    const lyrics = makeCategory({
      id: 'lyrics',
      supportsOrdering: true,
      providers: [
        makeModule({
          id: 'lyrics:lrclib',
          category: 'lyrics',
          priority: 100,
          defaultPriority: 100
        }),
        makeModule({
          id: 'lyrics:genius',
          category: 'lyrics',
          priority: 200,
          defaultPriority: 200
        }),
        makeModule({
          id: 'lyrics:ai-transcription',
          category: 'lyrics',
          supportsOrdering: false,
          priority: 300,
          defaultPriority: 300
        })
      ]
    });

    const updated = applyOrderToCategory(lyrics, ['lyrics:genius', 'lyrics:lrclib']);
    expect(updated.providers.map((p) => p.id)).toEqual([
      'lyrics:genius',
      'lyrics:lrclib',
      'lyrics:ai-transcription'
    ]);
    expect(updated.providers[0].priority).toBe(100);
    expect(updated.providers[0].priorityOverridden).toBe(true);
    expect(updated.providers[2].priority).toBe(300);
  });

  it('toggles, replaces, counts, and detects overrides accurately', () => {
    const categories = [makeCategory()];
    expect(categoryHasOverrides(categories[0])).toBe(false);
    expect(countEnabledProviders(categories)).toEqual({ enabled: 3, total: 3 });

    const toggled = applyToggleToCatalog(categories, 'cover:caa', false);
    expect(categoryHasOverrides(toggled[0])).toBe(true);
    expect(countEnabledProviders(toggled)).toEqual({ enabled: 2, total: 3 });

    const confirmed = replaceModuleInCatalog(
      toggled,
      makeModule({
        id: 'cover:caa',
        enabled: false,
        enabledOverridden: true,
        priority: 200,
        defaultPriority: 200
      })
    );
    expect(confirmed[0].providers[1].enabled).toBe(false);

    const reset = replaceCategoryInCatalog(confirmed, makeCategory());
    expect(categoryHasOverrides(reset[0])).toBe(false);
    expect(sameOrder(['a', 'b'], ['a', 'b'])).toBe(true);
    expect(sameOrder(['a', 'b'], ['b', 'a'])).toBe(false);
  });

  it('resolves Configure links only for admins and hides them for demo or non-admin users', () => {
    expect(resolveConfigureLink('/settings?tab=instance', { admin: true, demo: false })).toEqual({
      href: '/settings?tab=instance',
      label: 'Configure in Keys and integrations →'
    });
    expect(resolveConfigureLink('/settings?tab=sources', { admin: true, demo: false })).toEqual({
      href: '/settings?tab=sources',
      label: 'Configure in Sources →'
    });
    expect(resolveConfigureLink('/settings?tab=output', { admin: true, demo: false })).toEqual({
      href: '/settings?tab=output',
      label: 'Configure →'
    });

    expect(
      resolveConfigureLink('/settings?tab=instance', { admin: false, demo: false })
    ).toBeNull();
    expect(resolveConfigureLink('/settings?tab=sources', { admin: false, demo: false })).toBeNull();
    expect(resolveConfigureLink('/settings?tab=instance', { admin: true, demo: true })).toBeNull();
    expect(resolveConfigureLink('/settings?tab=sources', { admin: false, demo: true })).toBeNull();
    expect(resolveConfigureLink(null, { admin: true, demo: false })).toBeNull();
    expect(
      resolveConfigureLink('https://evil.example/settings?tab=instance', {
        admin: true,
        demo: false
      })
    ).toBeNull();
  });
});

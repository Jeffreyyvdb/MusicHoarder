<script lang="ts">
  import { flushSync } from 'svelte';
  import { page } from '$app/state';
  import {
    ArrowDown,
    ArrowUp,
    ChevronRight,
    GripVertical,
    Loader2,
    RotateCcw
  } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import SwitchRow from '#lib/components/settings/SwitchRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { settingsTargetHref, settingsTargetLabel } from '#lib/components/settings/sections.ts';
  import { createOptimisticCommitter } from '#lib/components/settings/optimistic.ts';
  import {
    applyOrderToCategory,
    applyToggleToCatalog,
    canReorderCategory,
    categoryHasOverrides,
    reorderList,
    replaceCategoryInCatalog,
    replaceModuleInCatalog,
    sameOrder,
    splitCategoryProviders
  } from '#lib/components/settings/provider-order.ts';
  import {
    reorderProviderCategory,
    resetProviderCategory,
    updateProviderModule,
    type ProviderCategoryDto,
    type ProviderModuleDto
  } from '#lib/api-client.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    categories: ProviderCategoryDto[] | null;
    loading?: boolean;
    failed?: boolean;
    admin?: boolean;
    onRetry?: () => void | Promise<void>;
    onCategoriesChange: (next: ProviderCategoryDto[]) => void;
    onModuleUpdated?: (updated: ProviderModuleDto) => void;
    onCategoryReset?: (updated: ProviderCategoryDto) => void;
    onAnnounce?: (message: string) => void;
  };

  const {
    categories,
    loading = false,
    failed = false,
    admin = false,
    onRetry,
    onCategoriesChange,
    onModuleUpdated,
    onCategoryReset,
    onAnnounce
  }: Props = $props();

  const user = $derived(page.data.user);

  function providerSetupLink(provider: ProviderModuleDto): { href: string; label: string } | null {
    if (provider.ready) return null;
    const audience =
      user ?? (admin ? { isAdmin: true, role: 'Admin' } : { isAdmin: false, role: 'Member' });
    const href = settingsTargetHref(provider.settingsTab, provider.settingsGroup, audience);
    if (!href) return null;
    const destination = settingsTargetLabel(provider.settingsTab, provider.settingsGroup);
    return {
      href,
      label: destination ? `Configure in ${destination}` : 'Configure in Settings'
    };
  }

  // Serialized write queue so rapid toggles or priority moves always settle in user order.
  let writeQueue: Promise<unknown> = Promise.resolve();
  function inOrder<T>(write: () => Promise<T>): Promise<T> {
    const run = writeQueue.then(write, write);
    writeQueue = run.catch(() => {});
    return run;
  }

  const commitToggle = createOptimisticCommitter<boolean>();
  const commitOrder = createOptimisticCommitter<string[]>(sameOrder);

  // Per-module save count (for switch spinner) and per-category save/reset/error states.
  let savingModules = $state<Record<string, number>>({});
  let savingOrder = $state<Record<string, number>>({});
  let resettingCategory = $state<Record<string, boolean>>({});
  let categoryErrors = $state<Record<string, string | null>>({});

  // Ordered-list element refs for scoped view transitions and pointer drag geometry.
  const listRefs = new Map<string, HTMLOListElement>();
  function registerList(node: HTMLOListElement, categoryId: string) {
    let currentId = categoryId;
    listRefs.set(currentId, node);
    return {
      update(nextId: string) {
        if (nextId !== currentId) {
          listRefs.delete(currentId);
          currentId = nextId;
          listRefs.set(currentId, node);
        }
      },
      destroy() {
        if (listRefs.get(currentId) === node) listRefs.delete(currentId);
      }
    };
  }

  function findCategory(categoryId: string): ProviderCategoryDto | undefined {
    return categories?.find((c) => c.id === categoryId);
  }

  function findModule(moduleId: string): ProviderModuleDto | undefined {
    if (!categories) return undefined;
    for (const cat of categories) {
      const found = cat.providers.find((p) => p.id === moduleId);
      if (found) return found;
    }
    return undefined;
  }

  function prefersReducedMotion(): boolean {
    return (
      typeof window !== 'undefined' &&
      typeof window.matchMedia === 'function' &&
      window.matchMedia('(prefers-reduced-motion: reduce)').matches
    );
  }

  function runWithViewTransition(categoryId: string, update: () => void): void {
    if (prefersReducedMotion()) {
      update();
      return;
    }
    const list = listRefs.get(categoryId) as
      | (HTMLOListElement & { startViewTransition?: (cb: () => void) => unknown })
      | undefined;
    if (list && typeof list.startViewTransition === 'function') {
      list.startViewTransition(() => flushSync(update));
      return;
    }
    if (typeof document !== 'undefined' && typeof document.startViewTransition === 'function') {
      document.startViewTransition(() => flushSync(update));
      return;
    }
    update();
  }

  // What the server last said is overridden. The screen marks a provider overridden as soon as it
  // is changed, so a refused save has to put that back too. Set before the first write in flight.
  const enabledOverrides = new Map<string, boolean>();
  const orderOverrides = new Map<string, Map<string, boolean>>();

  async function toggleModule(categoryId: string, moduleId: string, nextValue: boolean) {
    if (!categories || resettingCategory[categoryId]) return;
    categoryErrors = { ...categoryErrors, [categoryId]: null };
    if (!savingModules[moduleId]) {
      enabledOverrides.set(moduleId, findModule(moduleId)?.enabledOverridden ?? false);
    }
    savingModules = { ...savingModules, [moduleId]: (savingModules[moduleId] ?? 0) + 1 };

    const confirmation: { value?: ProviderModuleDto } = {};
    const err = await commitToggle(moduleId, {
      read: () => findModule(moduleId)?.enabled ?? false,
      write: (v) => {
        if (!categories) return;
        onCategoriesChange(applyToggleToCatalog(categories, moduleId, v));
      },
      next: nextValue,
      save: async () => {
        const updated = await inOrder(() => updateProviderModule(moduleId, nextValue));
        confirmation.value = updated;
        return updated.enabled;
      }
    });

    const confirmedModule = confirmation.value;
    if (confirmedModule) enabledOverrides.set(moduleId, confirmedModule.enabledOverridden);
    if (confirmedModule && categories) {
      const current = findModule(moduleId);
      if (current) {
        onCategoriesChange(
          replaceModuleInCatalog(categories, {
            ...current,
            enabledOverridden: confirmedModule.enabledOverridden,
            readinessReason: confirmedModule.readinessReason,
            settingsTab: confirmedModule.settingsTab ?? current.settingsTab,
            settingsGroup: confirmedModule.settingsGroup ?? current.settingsGroup,
            ready: confirmedModule.ready
          })
        );
      }
      onModuleUpdated?.(confirmedModule);
    }
    if (err) {
      const current = findModule(moduleId);
      if (current && categories) {
        const enabledOverridden = enabledOverrides.get(moduleId) ?? false;
        onCategoriesChange(replaceModuleInCatalog(categories, { ...current, enabledOverridden }));
      }
      categoryErrors = {
        ...categoryErrors,
        [categoryId]: err instanceof Error ? err.message : 'Could not save provider setting.'
      };
    }
    savingModules = {
      ...savingModules,
      [moduleId]: Math.max(0, (savingModules[moduleId] ?? 1) - 1)
    };
  }

  async function moveModule(
    categoryId: string,
    fromIndex: number,
    toIndex: number,
    opts: { animate?: boolean; focusTarget?: HTMLElement | null } = {}
  ) {
    const cat = findCategory(categoryId);
    if (!cat || !categories || resettingCategory[categoryId]) return;
    const { orderable } = splitCategoryProviders(cat);
    const currentOrder = orderable.map((p) => p.id);
    const nextOrder = reorderList(currentOrder, fromIndex, toIndex);
    if (!nextOrder) return;

    const movedProvider = orderable[fromIndex];
    categoryErrors = { ...categoryErrors, [categoryId]: null };
    if (!savingOrder[categoryId]) {
      orderOverrides.set(
        categoryId,
        new Map(cat.providers.map((p) => [p.id, p.priorityOverridden]))
      );
    }
    savingOrder = { ...savingOrder, [categoryId]: (savingOrder[categoryId] ?? 0) + 1 };

    const applyUpdate = (ids: string[]) => {
      if (!categories) return;
      const latest = findCategory(categoryId);
      if (!latest) return;
      const restoreFocus = opts.focusTarget && document.activeElement === opts.focusTarget;
      flushSync(() =>
        onCategoriesChange(replaceCategoryInCatalog(categories, applyOrderToCategory(latest, ids)))
      );
      if (
        restoreFocus &&
        opts.focusTarget?.isConnected &&
        document.activeElement === document.body
      ) {
        opts.focusTarget.focus({ preventScroll: true });
      }
    };

    const confirmation: { value?: ProviderCategoryDto } = {};
    const err = await commitOrder(categoryId, {
      read: () => {
        const latest = findCategory(categoryId);
        return latest ? splitCategoryProviders(latest).orderable.map((p) => p.id) : currentOrder;
      },
      write: (ids) => {
        if (opts.animate) {
          runWithViewTransition(categoryId, () => applyUpdate(ids));
        } else {
          flushSync(() => applyUpdate(ids));
        }
      },
      next: nextOrder,
      save: async () => {
        const updated = await inOrder(() => reorderProviderCategory(categoryId, nextOrder));
        confirmation.value = updated;
        return splitCategoryProviders(updated).orderable.map((p) => p.id);
      }
    });

    if (!err) {
      const confirmedCategory = confirmation.value;
      if (confirmedCategory && categories) {
        const current = findCategory(categoryId);
        const confirmed = new Map(
          confirmedCategory.providers.map((provider) => [provider.id, provider.priorityOverridden])
        );
        orderOverrides.set(categoryId, confirmed);
        if (current) {
          onCategoriesChange(
            replaceCategoryInCatalog(categories, {
              ...current,
              providers: current.providers.map((provider) => ({
                ...provider,
                priorityOverridden: confirmed.get(provider.id) ?? provider.priorityOverridden
              }))
            })
          );
        }
      }
      onAnnounce?.(
        `${movedProvider.displayName} moved to priority ${toIndex + 1} of ${orderable.length} in ${cat.label}.`
      );
    } else {
      const current = findCategory(categoryId);
      const held = orderOverrides.get(categoryId);
      if (current && categories && held) {
        onCategoriesChange(
          replaceCategoryInCatalog(categories, {
            ...current,
            providers: current.providers.map((provider) => ({
              ...provider,
              priorityOverridden: held.get(provider.id) ?? false
            }))
          })
        );
      }
      categoryErrors = {
        ...categoryErrors,
        [categoryId]: err instanceof Error ? err.message : 'Could not save fallback order.'
      };
    }

    savingOrder = {
      ...savingOrder,
      [categoryId]: Math.max(0, (savingOrder[categoryId] ?? 1) - 1)
    };
  }

  async function handleResetCategory(categoryId: string) {
    const cat = findCategory(categoryId);
    if (
      !cat ||
      !categories ||
      resettingCategory[categoryId] ||
      savingOrder[categoryId] ||
      cat.providers.some((provider) => savingModules[provider.id])
    )
      return;
    categoryErrors = { ...categoryErrors, [categoryId]: null };
    resettingCategory = { ...resettingCategory, [categoryId]: true };
    try {
      const updated = await inOrder(() => resetProviderCategory(categoryId));
      if (categories) {
        runWithViewTransition(categoryId, () => {
          if (categories) onCategoriesChange(replaceCategoryInCatalog(categories, updated));
        });
      }
      onCategoryReset?.(updated);
      onAnnounce?.(`${cat.label} reset to default settings.`);
    } catch (err) {
      categoryErrors = {
        ...categoryErrors,
        [categoryId]: err instanceof Error ? err.message : 'Could not reset category.'
      };
    } finally {
      resettingCategory = { ...resettingCategory, [categoryId]: false };
    }
  }

  // ── Pointer drag reordering on the drag handle ───────────────────────────────
  // Snapshot row midpoints once on pointerdown so pointermove never reads layout in a loop.
  type DragState = {
    categoryId: string;
    moduleId: string;
    fromIndex: number;
    targetIndex: number;
    pointerId: number;
    startY: number;
    currentY: number;
    rowHeight: number;
    midpoints: number[];
    moduleIds: string[];
  };
  let drag = $state<DragState | null>(null);

  function startDrag(
    event: PointerEvent,
    categoryId: string,
    moduleId: string,
    index: number
  ): void {
    if (resettingCategory[categoryId]) return;
    if (event.button !== 0 && event.pointerType === 'mouse') return;
    const list = listRefs.get(categoryId);
    if (!list) return;
    const rows = [...list.querySelectorAll<HTMLLIElement>(':scope > li')];
    if (rows.length < 2) return;

    const rects = rows.map((row) => row.getBoundingClientRect());
    const midpoints = rects.map((r) => (r.top + r.bottom) / 2);
    const rowHeight = rects[index]?.height ?? 56;

    const handle = event.currentTarget as HTMLElement;
    handle.setPointerCapture(event.pointerId);
    drag = {
      categoryId,
      moduleId,
      fromIndex: index,
      targetIndex: index,
      pointerId: event.pointerId,
      startY: event.clientY,
      currentY: event.clientY,
      rowHeight,
      midpoints,
      moduleIds: rows.map((row) => row.dataset.providerId ?? '')
    };
  }

  function moveDrag(event: PointerEvent): void {
    if (!drag || drag.pointerId !== event.pointerId) return;
    const y = event.clientY;
    let target = drag.fromIndex;
    if (y < drag.midpoints[drag.fromIndex]) {
      for (let i = 0; i < drag.fromIndex; i += 1) {
        if (y < drag.midpoints[i]) {
          target = i;
          break;
        }
      }
    } else {
      for (let i = drag.midpoints.length - 1; i > drag.fromIndex; i -= 1) {
        if (y > drag.midpoints[i]) {
          target = i;
          break;
        }
      }
    }
    drag = { ...drag, currentY: y, targetIndex: target };
  }

  function finishDrag(event: PointerEvent, commit: boolean): void {
    if (!drag || drag.pointerId !== event.pointerId) return;
    const handle = event.currentTarget as HTMLElement;
    if (handle.hasPointerCapture(event.pointerId)) {
      handle.releasePointerCapture(event.pointerId);
    }
    const { categoryId, fromIndex, targetIndex, moduleIds } = drag;
    drag = null;
    const category = findCategory(categoryId);
    if (
      commit &&
      category &&
      targetIndex !== fromIndex &&
      sameOrder(
        moduleIds,
        splitCategoryProviders(category).orderable.map((provider) => provider.id)
      )
    ) {
      void moveModule(categoryId, fromIndex, targetIndex, { animate: false });
    }
  }

  function dragRowTransform(categoryId: string, index: number): string | undefined {
    if (!drag || drag.categoryId !== categoryId) return undefined;
    if (index === drag.fromIndex) {
      return `translateY(${drag.currentY - drag.startY}px)`;
    }
    if (drag.fromIndex < drag.targetIndex && index > drag.fromIndex && index <= drag.targetIndex) {
      return `translateY(${-drag.rowHeight}px)`;
    }
    if (drag.fromIndex > drag.targetIndex && index >= drag.targetIndex && index < drag.fromIndex) {
      return `translateY(${drag.rowHeight}px)`;
    }
    return undefined;
  }

  function handleGripKeydown(
    event: KeyboardEvent,
    categoryId: string,
    index: number,
    length: number
  ): void {
    if (event.key === 'ArrowUp' && index > 0) {
      event.preventDefault();
      void moveModule(categoryId, index, index - 1, {
        animate: true,
        focusTarget: event.currentTarget as HTMLElement
      });
    } else if (event.key === 'ArrowDown' && index < length - 1) {
      event.preventDefault();
      void moveModule(categoryId, index, index + 1, {
        animate: true,
        focusTarget: event.currentTarget as HTMLElement
      });
    }
  }

  function safeId(moduleId: string): string {
    return `provider-switch-${moduleId.replace(/[^a-zA-Z0-9_-]/g, '-')}`;
  }
</script>

{#snippet setupLink(setup: { href: string; label: string })}
  <a
    href={setup.href}
    class="mh-target-min text-primary focus-visible:outline-ring mt-1 w-fit gap-0.5 rounded text-xs font-medium hover:underline focus-visible:outline-2 focus-visible:outline-offset-2"
  >
    <span>{setup.label}</span>
    <ChevronRight class="size-3.5 shrink-0" aria-hidden="true" />
  </a>
{/snippet}

{#if failed}
  <GroupedList.Section header="Provider modules" headingLevel={2}>
    {#if onRetry}
      <LoadErrorState
        variant="row"
        grouped={false}
        title="Couldn’t load provider settings"
        retryLabel="Try again"
        retrying={loading}
        {onRetry}
      />
    {:else}
      <GroupedList.Row
        role="alert"
        label="Provider modules"
        sublabel="Couldn’t load provider settings."
        value="Unavailable"
      />
    {/if}
  </GroupedList.Section>
{:else if loading || !categories}
  <GroupedList.Section header="Provider modules" headingLevel={2}>
    <GroupedList.Row label="Loading providers…">
      {#snippet trailing()}
        <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>
{:else}
  {#if admin}
    <div
      class="bg-card mx-4 flex flex-wrap items-center justify-between gap-x-4 gap-y-2 rounded-xl px-4 py-3.5 md:mx-0"
    >
      <p class="text-subheadline text-muted-foreground min-w-0 flex-1 md:text-xs">
        Configure API keys and integrations live in Keys and integrations without restarting your
        server.
      </p>
      <a
        href="/settings?tab=instance"
        class="text-body text-primary mh-target-min focus-ring shrink-0 rounded font-medium hover:underline md:text-sm"
      >
        Open Keys and integrations
      </a>
    </div>
  {/if}

  {#each categories as category (category.id)}
    {@const split = splitCategoryProviders(category)}
    {@const reorderable = canReorderCategory(category)}
    {@const hasOverrides = categoryHasOverrides(category)}
    {@const categoryError = categoryErrors[category.id]}
    {@const orderBusy = (savingOrder[category.id] ?? 0) > 0}
    {@const resetting = resettingCategory[category.id] ?? false}

    {#snippet sectionFooter()}
      <div class="flex flex-col gap-1.5">
        {#if categoryError}
          <StatusLine tone="error">{categoryError}</StatusLine>
        {/if}
        <div class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
          <p class="min-w-0 flex-1">
            {category.description}
            {#if reorderable}
              Priority runs from top to bottom.
            {/if}
          </p>
          {#if hasOverrides}
            <Button
              variant="link"
              size="xs"
              class="text-primary focus-visible:outline-ring aria-disabled:text-muted-foreground-dim inline-flex min-h-8 shrink-0 items-center gap-1 rounded px-1.5 text-xs font-medium no-underline hover:underline focus-visible:outline-2 focus-visible:outline-offset-2"
              busy={resetting ||
                orderBusy ||
                category.providers.some((provider) => savingModules[provider.id])}
              aria-label={`Reset defaults for ${category.label}`}
              onclick={() => void handleResetCategory(category.id)}
            >
              {#if resetting}
                <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
              {:else}
                <RotateCcw class="size-3.5" aria-hidden="true" />
              {/if}
              Reset defaults
            </Button>
          {/if}
        </div>
      </div>
    {/snippet}

    <GroupedList.Section header={category.label} headingLevel={2} footer={sectionFooter}>
      {#if reorderable}
        <ol role="list" class="list-none" use:registerList={category.id}>
          {#each split.orderable as provider, idx (provider.id)}
            {@const switchId = safeId(provider.id)}
            {@const descId = `${switchId}-desc`}
            {@const isFirst = idx === 0}
            {@const isLast = idx === split.orderable.length - 1}
            {@const isDragging = drag?.categoryId === category.id && drag?.moduleId === provider.id}
            {@const transform = dragRowTransform(category.id, idx)}
            {@const moduleBusy = (savingModules[provider.id] ?? 0) > 0 || orderBusy}
            {@const setup = providerSetupLink(provider)}

            <li
              data-slot="grouped-list-row"
              data-provider-id={provider.id}
              class={cn(
                'provider-order-row relative flex min-h-14 w-full items-center gap-2 px-4 py-2 text-left',
                'after:bg-separator after:pointer-events-none after:absolute after:right-0 after:bottom-0 after:left-12 after:h-(--hairline)',
                split.fixed.length === 0 && 'last:after:hidden',
                isDragging ? 'bg-card z-10 shadow-sm' : 'transition-transform duration-150'
              )}
              style:transform
            >
              <!-- Drag handle + fallback rank -->
              <button
                type="button"
                class="provider-drag-handle text-muted-foreground hover:text-foreground focus-visible:outline-ring -ml-1.5 flex min-h-9 min-w-9 shrink-0 cursor-grab items-center justify-center gap-0.5 rounded-md focus-visible:outline-2 focus-visible:outline-offset-2 active:cursor-grabbing"
                aria-label={`Reorder ${provider.displayName} in ${category.label} (priority ${idx + 1} of ${split.orderable.length}; use up and down arrow keys)`}
                onpointerdown={(e) => startDrag(e, category.id, provider.id, idx)}
                onpointermove={moveDrag}
                onpointerup={(e) => finishDrag(e, true)}
                onpointercancel={(e) => finishDrag(e, false)}
                onkeydown={(e) => handleGripKeydown(e, category.id, idx, split.orderable.length)}
              >
                <GripVertical class="size-4 shrink-0" aria-hidden="true" />
                <span
                  class={cn(
                    'w-3 text-center text-xs font-medium tabular-nums',
                    provider.enabled ? 'text-muted-foreground' : 'text-muted-foreground-dim'
                  )}
                  aria-hidden="true"
                >
                  {idx + 1}
                </span>
              </button>

              <!-- Switch label + description + readiness note; setup link stays outside <label>. -->
              <div class="flex min-w-0 flex-1 flex-col justify-center py-0.5">
                <label for={switchId} class="flex min-w-0 cursor-pointer flex-col select-none">
                  <span class="text-body text-foreground md:text-sm">{provider.displayName}</span>
                  <span id={descId} class="text-subheadline text-muted-foreground md:text-xs">
                    {provider.description}
                    {#if !provider.ready && provider.readinessReason}
                      <span class="text-warning-text mt-0.5 block">{provider.readinessReason}</span>
                    {/if}
                  </span>
                </label>
                {#if setup}
                  {@render setupLink(setup)}
                {/if}
              </div>

              <!-- Explicit always-visible Move Up / Move Down buttons (keyboard + touch friendly) -->
              <div class="flex shrink-0 items-center gap-0.5">
                <button
                  type="button"
                  class={cn(
                    'provider-move-btn focus-visible:outline-ring inline-flex min-h-8 min-w-8 items-center justify-center rounded-md focus-visible:outline-2 focus-visible:outline-offset-2',
                    isFirst
                      ? 'text-muted-foreground-dim cursor-not-allowed'
                      : 'text-foreground hover:bg-accent cursor-pointer'
                  )}
                  aria-label={`Move ${provider.displayName} up in ${category.label}`}
                  aria-disabled={isFirst ? 'true' : undefined}
                  onclick={(e) => {
                    if (isFirst) return;
                    void moveModule(category.id, idx, idx - 1, {
                      animate: true,
                      focusTarget: e.currentTarget
                    });
                  }}
                >
                  <ArrowUp class="size-3.5" aria-hidden="true" />
                </button>
                <button
                  type="button"
                  class={cn(
                    'provider-move-btn focus-visible:outline-ring inline-flex min-h-8 min-w-8 items-center justify-center rounded-md focus-visible:outline-2 focus-visible:outline-offset-2',
                    isLast
                      ? 'text-muted-foreground-dim cursor-not-allowed'
                      : 'text-foreground hover:bg-accent cursor-pointer'
                  )}
                  aria-label={`Move ${provider.displayName} down in ${category.label}`}
                  aria-disabled={isLast ? 'true' : undefined}
                  onclick={(e) => {
                    if (isLast) return;
                    void moveModule(category.id, idx, idx + 1, {
                      animate: true,
                      focusTarget: e.currentTarget
                    });
                  }}
                >
                  <ArrowDown class="size-3.5" aria-hidden="true" />
                </button>
              </div>

              {#if moduleBusy}
                <span class="flex shrink-0 items-center">
                  <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
                  <span class="sr-only">Saving</span>
                </span>
              {/if}

              <span class="ml-1 flex shrink-0 items-center">
                <Switch
                  id={switchId}
                  bind:checked={
                    () => provider.enabled, (v) => void toggleModule(category.id, provider.id, v)
                  }
                  aria-label={`${provider.displayName} (${category.label})`}
                  aria-describedby={descId}
                  aria-busy={moduleBusy || undefined}
                />
              </span>
            </li>
          {/each}
        </ol>
      {/if}

      {#each split.fixed as provider (provider.id)}
        {@const setup = providerSetupLink(provider)}
        {@const moduleBusy = (savingModules[provider.id] ?? 0) > 0}
        {#if setup}
          {@const switchId = safeId(provider.id)}
          {@const descId = `${switchId}-desc`}
          <div
            data-slot="grouped-list-row"
            class="after:bg-separator relative grid min-h-14 w-full grid-cols-[auto_minmax(0,1fr)_auto_auto] items-center px-4 py-2 text-left after:col-start-2 after:col-end-5 after:row-start-1 after:-mr-4 after:-mb-2 after:h-(--hairline) after:self-end last:after:hidden"
          >
            <div class="col-start-2 row-start-1 flex min-w-0 flex-col justify-center py-0.5">
              <label for={switchId} class="flex min-w-0 cursor-pointer flex-col select-none">
                <span class="text-body text-foreground md:text-sm">{provider.displayName}</span>
                <span id={descId} class="text-subheadline text-muted-foreground md:text-xs">
                  {provider.description}
                  {#if !provider.ready && provider.readinessReason}
                    <span class="text-warning-text mt-0.5 block">{provider.readinessReason}</span>
                  {/if}
                </span>
              </label>
              {@render setupLink(setup)}
            </div>
            {#if moduleBusy}
              <span class="col-start-3 row-start-1 ml-3 flex items-center">
                <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
                <span class="sr-only">Saving</span>
              </span>
            {/if}
            <span class="col-start-4 row-start-1 ml-3 flex items-center">
              <Switch
                id={switchId}
                bind:checked={
                  () => provider.enabled, (v) => void toggleModule(category.id, provider.id, v)
                }
                aria-label={`${provider.displayName} (${category.label})`}
                aria-describedby={descId}
                aria-busy={moduleBusy || undefined}
              />
            </span>
          </div>
        {:else}
          <SwitchRow
            label={provider.displayName}
            ariaLabel={`${provider.displayName} (${category.label})`}
            checked={provider.enabled}
            busy={moduleBusy}
            onCheckedChange={(v) => void toggleModule(category.id, provider.id, v)}
          >
            {#snippet sublabel()}
              {provider.description}
              {#if !provider.ready && provider.readinessReason}
                <span class="text-warning-text mt-0.5 block">{provider.readinessReason}</span>
              {/if}
            {/snippet}
          </SwitchRow>
        {/if}
      {/each}
    </GroupedList.Section>
  {/each}
{/if}

<style>
  .provider-order-row {
    view-transition-name: match-element;
  }

  .provider-drag-handle {
    touch-action: pan-x;
  }

  @media (pointer: coarse) {
    .provider-move-btn {
      min-block-size: 2.5rem;
      min-inline-size: 2.5rem;
    }
  }

  @media (prefers-reduced-motion: reduce) {
    :global(::view-transition-group(*)),
    :global(::view-transition-old(*)),
    :global(::view-transition-new(*)) {
      animation: none;
    }
  }
</style>

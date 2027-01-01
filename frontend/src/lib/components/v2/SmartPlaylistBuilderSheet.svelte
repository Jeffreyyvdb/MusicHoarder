<script lang="ts">
  import { untrack } from 'svelte';
  import { FolderPlus, Loader2, Plus, Sparkles, Trash2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { nativeSelectVariants } from '#lib/components/ui/native-select/index.ts';
  import { SelectionCheckbox } from '#lib/components/ui/selection-checkbox/index.ts';
  import { cn } from '#lib/utils.js';
  import {
    previewSmartPlaylist,
    type SmartPlaylistPreviewResponse,
    type SmartPlaylistRules,
    type SmartRuleField,
    type SmartRuleGroup,
    type SmartRuleMatch,
    type SmartRuleNode,
    type SmartRuleOperator,
    type SmartRuleSortDirection
  } from '#lib/api/playlists.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { ratingPrefs } from '#lib/stores/rating-prefs.svelte.ts';
  import {
    addConditionToGroup,
    addSubgroupToGroup,
    changeConditionField,
    changeConditionOperator,
    countConditions,
    createDefaultSmartRules,
    fieldDefinition,
    formatGroupLabel,
    MAX_SMART_CONDITIONS,
    MAX_SMART_RELATIVE_DAYS,
    MAX_SMART_RESULT_LIMIT,
    MAX_SMART_RULE_DEPTH,
    MAX_SMART_STRING_LENGTH,
    normalizeDraftForApi,
    operatorDefinition,
    operatorsForField,
    prepareAddNodeFocusHandoff,
    prepareNodeRemovalFocusHandoff,
    removeNodeFromGroup,
    serializeRulePath,
    setGroupMatch,
    SMART_FIELDS,
    updateNodeInGroup,
    validateDraftFieldErrors,
    type SmartBuilderElementLookup
  } from './smart-playlist-builder.ts';

  type Props = {
    open?: boolean;
    title?: string;
    actionLabel?: string;
    initialName?: string;
    initialRules?: SmartPlaylistRules | null;
    onsubmit: (name: string, rules: SmartPlaylistRules) => Promise<void>;
  };

  let {
    open = $bindable(false),
    title = 'New Smart Playlist',
    actionLabel = 'Create',
    initialName = '',
    initialRules = null,
    onsubmit
  }: Props = $props();

  const uid = $props.id();
  const validationErrorId = `${uid}-validation-error`;
  const limitErrorId = `${uid}-limit-error`;

  const initialSeed = untrack(() =>
    initialRules ? $state.snapshot(initialRules) : createDefaultSmartRules()
  );
  let name = $state(untrack(() => initialName));
  let rules = $state<SmartPlaylistRules>(initialSeed);
  let limitEnabled = $state(initialSeed.limit != null);
  // A number input binds a number, and null while it is empty.
  let limitValue = $state<number | null>(initialSeed.limit ?? 50);
  let saving = $state(false);
  let saveError = $state<string | null>(null);

  let preview = $state<SmartPlaylistPreviewResponse | null>(null);
  let previewLoading = $state(false);
  let previewError = $state<string | null>(null);

  let nameInput = $state<HTMLInputElement | null>(null);
  let rulesContainerEl = $state<HTMLDivElement | null>(null);

  $effect(() => {
    if (open) {
      // Untracked: a refresh while the sheet is open must not undo the edits.
      name = untrack(() => initialName);
      const seed = untrack(() =>
        initialRules ? $state.snapshot(initialRules) : createDefaultSmartRules()
      );
      rules = seed;
      limitEnabled = seed.limit != null;
      limitValue = seed.limit ?? 50;
      saving = false;
      saveError = null;
      preview = null;
      previewError = null;
    }
  });

  /** Rating is offered only with star ratings on, or where this playlist already uses it. */
  function offeredFields(current: SmartRuleField | null | undefined) {
    return SMART_FIELDS.filter(
      (f) => f.value !== 'rating' || ratingPrefs.enabled || current === 'rating'
    );
  }

  const effectiveLimit = $derived.by((): number | null => {
    if (!limitEnabled) return null;
    return limitValue ?? Number.NaN;
  });

  const currentRules = $derived<SmartPlaylistRules>({
    ...rules,
    limit: effectiveLimit
  });

  const totalConditions = $derived(countConditions(rules.root));
  const draftValidation = $derived(validateDraftFieldErrors(currentRules));
  const draftValidationError = $derived(draftValidation.summary);
  const limitValidationError = $derived(draftValidation.limit ?? null);
  const limitDescribedBy = $derived(
    limitValidationError
      ? limitValidationError === draftValidationError
        ? validationErrorId
        : limitErrorId
      : undefined
  );
  const canSave = $derived(!saving && name.trim().length > 0 && draftValidationError === null);
  const previewTotalMatchCount = $derived(
    preview ? (preview.totalMatchCount ?? preview.matchCount) : 0
  );
  const previewIncludedCount = $derived(
    preview ? (preview.includedCount ?? preview.matchCount) : 0
  );
  const isPreviewCapped = $derived(
    preview != null && previewTotalMatchCount > previewIncludedCount
  );

  function matchCountLabel(count: number): string {
    return `${count.toLocaleString()} ${count === 1 ? 'match' : 'matches'}`;
  }

  // Live debounced preview whenever the draft rules change while the sheet is open.
  $effect(() => {
    if (!open) return;
    const validation = draftValidationError;
    if (validation !== null) {
      preview = null;
      previewError = null;
      previewLoading = false;
      return;
    }

    const payload = normalizeDraftForApi(currentRules);
    const controller = new AbortController();
    previewLoading = true;
    previewError = null;

    const timer = setTimeout(() => {
      void previewSmartPlaylist(payload, controller.signal)
        .then((res) => {
          if (controller.signal.aborted) return;
          preview = res;
          previewError = null;
        })
        .catch((err: unknown) => {
          if (controller.signal.aborted) return;
          preview = null;
          previewError = err instanceof Error ? err.message : 'Could not preview rules.';
        })
        .finally(() => {
          if (!controller.signal.aborted) previewLoading = false;
        });
    }, 250);

    return () => {
      clearTimeout(timer);
      controller.abort();
    };
  });

  function queryControl(selector: string): HTMLElement | null {
    return rulesContainerEl?.querySelector<HTMLElement>(selector) ?? null;
  }

  const elementLookup: SmartBuilderElementLookup = {
    getGroupContainer: (groupKey) =>
      queryControl(`[data-smart-group="${groupKey}"]`) ?? rulesContainerEl,
    getGroupMatchSelect: (groupKey) => queryControl(`[data-smart-group-match="${groupKey}"]`),
    getRuleFieldSelect: (nodeKey) => queryControl(`[data-smart-rule-field="${nodeKey}"]`),
    getRemoveButton: (nodeKey) => queryControl(`[data-smart-remove-node="${nodeKey}"]`),
    getAddButton: (groupKey, kind) => queryControl(`[data-smart-add-${kind}="${groupKey}"]`)
  };

  function onMatchChange(path: readonly number[], next: SmartRuleMatch) {
    rules = { ...rules, root: setGroupMatch(rules.root, path, next) };
  }

  function onAddRule(path: readonly number[]) {
    const group = getGroupAtPath(rules.root, path);
    if (!group || totalConditions >= MAX_SMART_CONDITIONS) return;
    const handoff = prepareAddNodeFocusHandoff(elementLookup, path, group.rules.length, 'rule');
    const nextRoot = addConditionToGroup(rules.root, path, 'genre');
    rules = { ...rules, root: nextRoot };
    void handoff.completeIfLimitReached(countConditions(nextRoot));
  }

  function onAddGroup(path: readonly number[], depth: number) {
    const group = getGroupAtPath(rules.root, path);
    if (!group || depth >= MAX_SMART_RULE_DEPTH || totalConditions >= MAX_SMART_CONDITIONS) return;
    const handoff = prepareAddNodeFocusHandoff(elementLookup, path, group.rules.length, 'group');
    const nextRoot = addSubgroupToGroup(rules.root, path, depth);
    rules = { ...rules, root: nextRoot };
    void handoff.completeIfLimitReached(countConditions(nextRoot));
  }

  function onRemoveNode(path: readonly number[], index: number) {
    const group = getGroupAtPath(rules.root, path);
    if (!group || group.rules.length <= 1) return;
    const handoff = prepareNodeRemovalFocusHandoff(elementLookup, path, group.rules.length, index);
    rules = { ...rules, root: removeNodeFromGroup(rules.root, path, index) };
    void handoff.complete();
  }

  function changeCondition(
    path: readonly number[],
    index: number,
    change: (node: SmartRuleNode) => SmartRuleNode
  ) {
    const node = getGroupAtPath(rules.root, path)?.rules[index];
    if (!node || node.type !== 'condition') return;
    rules = { ...rules, root: updateNodeInGroup(rules.root, path, index, change(node)) };
  }

  function parseValue(raw: string, mode: 'text' | 'number' | 'date' | 'days'): string | number {
    if (mode !== 'number' && mode !== 'days') return raw;
    return raw.trim() === '' ? '' : Number(raw);
  }

  function getGroupAtPath(root: SmartRuleGroup, path: readonly number[]): SmartRuleGroup | null {
    let current: SmartRuleGroup = root;
    for (const idx of path) {
      const child = current.rules[idx];
      if (!child || child.type !== 'group') return null;
      current = { match: child.match ?? 'all', rules: child.rules ?? [] };
    }
    return current;
  }

  async function submit() {
    if (!canSave) return;
    saving = true;
    saveError = null;
    try {
      await onsubmit(name.trim(), normalizeDraftForApi(currentRules));
      open = false;
    } catch (err) {
      saveError = err instanceof Error ? err.message : 'Could not save smart playlist.';
    } finally {
      saving = false;
    }
  }
</script>

{#snippet renderGroup(group: SmartRuleGroup, path: readonly number[], depth: number)}
  {@const groupKey = serializeRulePath(path)}
  {@const groupLabel = formatGroupLabel(path)}
  <fieldset
    data-smart-group={groupKey}
    class={
      depth === 1
        ? 'border-border bg-card m-0 flex min-w-0 flex-col gap-3 rounded-xl border p-3'
        : 'border-border bg-muted m-0 flex min-w-0 flex-col gap-2.5 rounded-lg border p-2.5'
    }
  >
    <legend class="sr-only">{groupLabel}</legend>
    <div class="flex flex-wrap items-center justify-between gap-2">
      <div class="flex items-center gap-2 text-xs font-medium">
        <span class="text-muted-foreground">Match</span>
        <select
          data-smart-group-match={groupKey}
          aria-label={`Match mode for ${groupLabel}`}
          value={group.match}
          onchange={(e) => onMatchChange(path, e.currentTarget.value as SmartRuleMatch)}
          class={cn(nativeSelectVariants({ size: 'sm' }), 'font-medium')}
        >
          <option value="all">all (AND)</option>
          <option value="any">any (OR)</option>
        </select>
        <span class="text-muted-foreground">of the following</span>
      </div>

      <div class="flex items-center gap-1.5">
        <Button
          type="button"
          variant="outline"
          size="sm"
          disabled={totalConditions >= MAX_SMART_CONDITIONS}
          onclick={() => onAddRule(path)}
          data-smart-add-rule={groupKey}
          aria-label={`Rule, add to ${groupLabel}`}
          class="h-9 gap-1 px-2.5 text-xs"
        >
          <Plus class="size-3.5" aria-hidden="true" />
          Rule
        </Button>
        {#if depth < MAX_SMART_RULE_DEPTH}
          <Button
            type="button"
            variant="outline"
            size="sm"
            disabled={totalConditions >= MAX_SMART_CONDITIONS}
            onclick={() => onAddGroup(path, depth)}
            data-smart-add-group={groupKey}
            aria-label={`Group, add nested to ${groupLabel}`}
            class="h-9 gap-1 px-2.5 text-xs"
          >
            <FolderPlus class="size-3.5" aria-hidden="true" />
            Group
          </Button>
        {/if}
      </div>
    </div>

    <div class="flex flex-col gap-2">
      {#each group.rules as node, idx (idx)}
        {@const nodeKey = serializeRulePath([...path, idx])}
        {#if node.type === 'group'}
          <div class="flex flex-col gap-1.5">
            {@render renderGroup(
              { match: node.match ?? 'all', rules: node.rules ?? [] },
              [...path, idx],
              depth + 1
            )}
            {#if group.rules.length > 1}
              <div class="flex justify-end">
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  onclick={() => onRemoveNode(path, idx)}
                  data-smart-remove-node={nodeKey}
                  aria-label={`Remove group ${idx + 1} in ${groupLabel}`}
                  class="text-muted-foreground hover:text-destructive-text h-9 gap-1 px-2 text-xs"
                >
                  <Trash2 class="size-3.5" aria-hidden="true" />
                  Remove group
                </Button>
              </div>
            {/if}
          </div>
        {:else}
          {@const field = node.field ?? 'genre'}
          {@const ops = operatorsForField(field)}
          {@const op = node.operator ?? fieldDefinition(field).defaultOperator}
          {@const opDef = operatorDefinition(field, op)}
          {@const fieldDef = fieldDefinition(field)}
          {@const fieldError = draftValidation.fields[nodeKey] ?? null}
          {@const fieldErrorId = `${uid}-rule-error-${nodeKey}`}
          {@const fieldDescribedBy = fieldError
            ? fieldError === draftValidationError
              ? validationErrorId
              : fieldErrorId
            : undefined}
          <div class="flex flex-wrap items-center gap-2">
            <select
              data-smart-rule-field={nodeKey}
              aria-label={`Field for rule ${idx + 1} in ${groupLabel}`}
              value={field}
              onchange={(e) => {
                const next = e.currentTarget.value as SmartRuleField;
                changeCondition(path, idx, (node) => changeConditionField(node, next));
              }}
              class={cn(nativeSelectVariants({ size: 'sm' }), 'min-w-[120px] flex-1 sm:flex-none')}
            >
              {#each offeredFields(field) as f (f.value)}
                <option value={f.value}>{f.label}</option>
              {/each}
            </select>

            <select
              aria-label={`Operator for rule ${idx + 1} in ${groupLabel}`}
              value={op}
              onchange={(e) => {
                const next = e.currentTarget.value as SmartRuleOperator;
                changeCondition(path, idx, (node) => changeConditionOperator(node, next));
              }}
              class={cn(nativeSelectVariants({ size: 'sm' }), 'min-w-[130px] flex-1 sm:flex-none')}
            >
              {#each ops as o (o.value)}
                <option value={o.value}>{o.label}</option>
              {/each}
            </select>

            {#if opDef.needsValue && opDef.valueMode}
              {@const mode = opDef.valueMode}
              <Input
                type={
                  mode === 'date'
                    ? 'date'
                    : mode === 'number' || mode === 'days'
                      ? 'number'
                      : 'text'
                }
                min={
                  mode === 'days'
                    ? 1
                    : field === 'rating' && mode === 'number'
                      ? 1
                      : mode === 'number'
                        ? 0
                        : undefined
                }
                max={
                  mode === 'days'
                    ? MAX_SMART_RELATIVE_DAYS
                    : field === 'rating' && mode === 'number'
                      ? 5
                      : undefined
                }
                maxlength={mode === 'text' ? MAX_SMART_STRING_LENGTH : undefined}
                value={node.value ?? ''}
                placeholder={mode === 'days' ? '30' : (fieldDef.placeholder ?? 'Value')}
                aria-label={`Value for ${fieldDef.label} rule ${idx + 1} in ${groupLabel}`}
                aria-invalid={fieldError ? 'true' : undefined}
                aria-describedby={fieldDescribedBy}
                oninput={(e) => {
                  const value = parseValue(e.currentTarget.value, mode);
                  changeCondition(path, idx, (node) => ({ ...node, value }));
                }}
                class="h-9 w-auto min-w-[120px] flex-1 rounded-md px-2.5 text-xs md:h-9 md:text-xs"
              />
              {#if fieldError && fieldError !== draftValidationError}
                <span id={fieldErrorId} class="sr-only">{fieldError}</span>
              {/if}
            {/if}

            {#if group.rules.length > 1}
              <Button
                type="button"
                variant="ghost"
                size="icon"
                onclick={() => onRemoveNode(path, idx)}
                data-smart-remove-node={nodeKey}
                aria-label={`Remove rule ${idx + 1} in ${groupLabel}`}
                title="Remove rule"
                class="text-muted-foreground hover:text-destructive-text size-9 shrink-0"
              >
                <Trash2 class="size-4" aria-hidden="true" />
              </Button>
            {/if}
          </div>
        {/if}
      {/each}
    </div>
  </fieldset>
{/snippet}

<BottomSheet.Root
  bind:open
  {title}
  description="Updates automatically as your library and listening history change."
  onOpenAutoFocus={(e) => {
    e.preventDefault();
    nameInput?.focus();
  }}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (open = false)}>Cancel</BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={submit} disabled={!canSave}>
      {#if saving}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      {actionLabel}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-5 pt-1 pb-4">
    {#if saveError}
      <p
        role="alert"
        class="bg-destructive/10 dark:bg-destructive/12 text-destructive-text rounded-lg px-3 py-2 text-xs font-medium"
      >
        {saveError}
      </p>
    {/if}

    <GroupedList.Section header="Name">
      <GroupedList.Row>
        <input
          bind:this={nameInput}
          bind:value={name}
          type="text"
          maxlength={200}
          autocapitalize="sentences"
          autocomplete="off"
          aria-label="Smart playlist name"
          placeholder="e.g. Modern Rock Favourites"
          class="placeholder:text-muted-foreground text-body w-full min-w-0 bg-transparent py-2.5 focus-visible:outline-hidden md:py-1.5 md:text-sm"
        />
      </GroupedList.Row>
    </GroupedList.Section>

    <div class="flex flex-col gap-2" bind:this={rulesContainerEl}>
      <div class="flex items-center justify-between px-1">
        <h3 class="text-footnote text-muted-foreground font-semibold tracking-wide uppercase">
          Rules
        </h3>
        <span class="text-footnote text-muted-foreground tabular-nums">
          {totalConditions} / {MAX_SMART_CONDITIONS} conditions
        </span>
      </div>
      {@render renderGroup(rules.root, [], 1)}
    </div>

    <div class="border-border bg-card flex flex-col gap-3 rounded-xl border p-3">
      <h3 class="text-footnote text-muted-foreground font-semibold tracking-wide uppercase">
        Order &amp; limit
      </h3>
      <div class="flex flex-wrap items-center gap-2">
        <label class="text-muted-foreground text-xs" for="smart-sort-field">Sort by</label>
        <select
          id="smart-sort-field"
          value={rules.sortBy ?? 'acquiredAtUtc'}
          onchange={(e) => (rules = { ...rules, sortBy: e.currentTarget.value as SmartRuleField })}
          class={nativeSelectVariants({ size: 'sm' })}
        >
          {#each offeredFields(rules.sortBy) as f (f.value)}
            <option value={f.value}>{f.label}</option>
          {/each}
        </select>

        <select
          aria-label="Sort direction"
          value={rules.sortDirection ?? 'desc'}
          onchange={(e) =>
            (rules = { ...rules, sortDirection: e.currentTarget.value as SmartRuleSortDirection })
          }
          class={nativeSelectVariants({ size: 'sm' })}
        >
          <option value="desc">Descending</option>
          <option value="asc">Ascending</option>
        </select>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <label class="flex min-h-9 cursor-pointer items-center gap-2 text-xs">
          <span class="relative inline-flex size-4 shrink-0 items-center justify-center">
            <input
              type="checkbox"
              bind:checked={limitEnabled}
              class="focus-ring peer absolute inset-0 cursor-pointer appearance-none rounded-[4px]"
            />
            <SelectionCheckbox
              checked={limitEnabled}
              class={cn('pointer-events-none', !limitEnabled && 'peer-hover:border-foreground')}
            />
          </span>
          <span>Limit tracks</span>
        </label>
        {#if limitEnabled}
          <Input
            type="number"
            min={1}
            max={MAX_SMART_RESULT_LIMIT}
            bind:value={limitValue}
            aria-label="Maximum number of tracks"
            aria-invalid={limitValidationError ? 'true' : undefined}
            aria-describedby={limitDescribedBy}
            class="h-9 w-24 rounded-md px-2.5 text-xs tabular-nums md:h-9 md:text-xs"
          />
          {#if limitValidationError && limitValidationError !== draftValidationError}
            <span id={limitErrorId} class="sr-only">{limitValidationError}</span>
          {/if}
          <span class="text-footnote text-muted-foreground">max {MAX_SMART_RESULT_LIMIT}</span>
        {/if}
      </div>
    </div>

    <div class="border-border bg-card flex flex-col gap-2.5 rounded-xl border p-3">
      <div class="flex items-center justify-between gap-2">
        <div class="flex items-center gap-1.5 text-xs font-semibold">
          <Sparkles class="text-primary size-3.5" aria-hidden="true" />
          <span>Live preview</span>
        </div>
        <div
          role="status"
          aria-live="polite"
          class="text-footnote text-muted-foreground tabular-nums"
        >
          {#if draftValidationError}
            Incomplete rules
          {:else if previewLoading}
            Checking library…
          {:else if preview}
            {#if isPreviewCapped}
              {matchCountLabel(previewTotalMatchCount)} · capped at
              {previewIncludedCount.toLocaleString()}
            {:else}
              {matchCountLabel(previewTotalMatchCount)}
            {/if}
          {/if}
        </div>
      </div>

      {#if draftValidationError}
        <p id={validationErrorId} class="text-footnote text-muted-foreground">
          {draftValidationError}
        </p>
      {:else if previewError}
        <p role="alert" class="text-destructive-text text-xs">{previewError}</p>
      {:else if preview && preview.sampleTracks.length > 0}
        {@const shownCount = Math.min(preview.sampleTracks.length, 6)}
        <ul class="divide-border/60 divide-y" aria-label="Sample matching tracks">
          {#each preview.sampleTracks.slice(0, 6) as track (track.songId)}
            <li class="flex items-center justify-between gap-3 py-1.5 text-xs">
              <div class="min-w-0 flex-1">
                <p class="truncate font-medium">{track.title}</p>
                <p class="text-muted-foreground truncate">
                  {track.artist}{track.album ? ` · ${track.album}` : ''}{track.year
                    ? ` · ${track.year}`
                    : ''}
                </p>
              </div>
              {#if track.durationSeconds}
                <span class="text-muted-foreground shrink-0 tabular-nums">
                  {formatDuration(track.durationSeconds)}
                </span>
              {/if}
            </li>
          {/each}
        </ul>
        {#if isPreviewCapped || previewTotalMatchCount > shownCount}
          <div class="border-border/60 flex items-center justify-between gap-2 border-t pt-2">
            <p class="text-footnote text-muted-foreground">
              {#if isPreviewCapped}
                Showing {shownCount.toLocaleString()} of
                {previewIncludedCount.toLocaleString()} included ({previewTotalMatchCount.toLocaleString()}
                total {previewTotalMatchCount === 1 ? 'match' : 'matches'})
              {:else}
                Showing {shownCount.toLocaleString()} of
                {previewTotalMatchCount.toLocaleString()} total
                {previewTotalMatchCount === 1 ? 'match' : 'matches'}
              {/if}
            </p>
            {#if isPreviewCapped && limitEnabled}
              <Button
                type="button"
                variant="ghost"
                size="sm"
                onclick={() => (limitEnabled = false)}
                class="text-primary hover:text-primary h-7 shrink-0 px-2 text-xs font-medium"
              >
                Remove limit
              </Button>
            {/if}
          </div>
        {/if}
      {:else if preview && !previewLoading}
        <p class="text-footnote text-muted-foreground">
          No tracks match these rules yet. You can still save and matching tracks will appear
          automatically.
        </p>
      {/if}
    </div>
  </div>
</BottomSheet.Root>

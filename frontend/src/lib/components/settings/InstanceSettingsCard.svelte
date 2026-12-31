<script lang="ts">
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { barGlass } from '#lib/glass/surfaces.ts';
  import { onMount, tick } from 'svelte';
  import { page } from '$app/state';
  import { Loader2 } from '@lucide/svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import FieldRow from '#lib/components/settings/FieldRow.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { prefersReducedMotion } from '#lib/motion.ts';
  import { captureFocusHandoff, type FocusTargetCandidate } from '#lib/focus-handoff.ts';
  import { blurAfterPointerClick } from '#lib/utils.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    fetchInstanceSettings,
    saveInstanceSettings,
    type InstanceSettingView,
    type InstanceSettings
  } from '#lib/api-client.ts';
  import {
    canRemove,
    changesFor,
    dirtyGroupsFor,
    groupSettings,
    initialDrafts,
    isEditable,
    keySourceOf,
    labelOf,
    problemsFor,
    splitErrors,
    unsavedChangesLabel,
    type Draft,
    type SettingsGroup
  } from '#lib/components/settings/instance-settings.ts';

  type Props = {
    /** Whether the Keys and integrations pane is currently visible. */
    active?: boolean;
    /** Bound by the parent to show an unsaved indicator and guard leaving /settings. */
    dirty?: boolean;
    /** Measured height (px) of the active sticky save bar so the scrollport can reserve bottom scroll-padding. */
    stickyBarHeight?: number;
    /** A group was stored: what depends on it (a provider's missing key) can be asked again. */
    onSaved?: () => void;
  };

  let {
    active = true,
    dirty = $bindable(false),
    stickyBarHeight = $bindable(0),
    onSaved
  }: Props = $props();

  /**
   * Keys and integrations an admin can set here instead of in the server's environment. The
   * parent renders this for an admin only: it is instance-wide credential state, and the API
   * refuses everyone else. A value the environment sets wins and is shown read-only, naming the
   * variable. A secret never comes back from the server, so it shows as set or not set.
   */
  type Outcome = {
    saved: boolean;
    general: string[];
    byKey: Record<string, string[]>;
  };

  let data = $state<InstanceSettings | null>(null);
  let loading = $state(true);
  let loadError = $state<string | null>(null);
  let drafts = $state<Record<string, Draft>>({});
  let saving = $state<string | null>(null);
  let savingAll = $state(false);
  let outcomes = $state<Record<string, Outcome>>({});
  let highlightedGroup = $state<string | null>(null);
  let lastScrolledGroup: string | null = null;
  let stickySaveBarEl = $state<HTMLDivElement | null>(null);

  const groups = $derived(data ? groupSettings(data.settings) : []);
  const targetGroup = $derived(page.url.searchParams.get('group'));

  $effect(() => {
    if (!active) {
      lastScrolledGroup = null;
      highlightedGroup = null;
      return;
    }
    const target = targetGroup;
    if (!target || groups.length === 0) return;
    if (lastScrolledGroup === target) return;
    if (!groups.some((g) => g.id === target)) return;

    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    void tick().then(() => {
      if (cancelled) return;
      const el = document.getElementById(`instance-group-${target}`);
      if (!el) return;
      lastScrolledGroup = target;
      el.scrollIntoView({
        behavior: prefersReducedMotion() ? 'auto' : 'smooth',
        block: 'start'
      });
      highlightedGroup = target;
      timer = setTimeout(() => {
        if (highlightedGroup === target) highlightedGroup = null;
      }, 2200);
    });

    return () => {
      cancelled = true;
      if (timer !== undefined) clearTimeout(timer);
    };
  });

  const problemKeys = $derived(new Set(data?.problems.flatMap((p) => p.keys)));
  const isSaving = $derived(saving !== null || savingAll);
  const allChanges = $derived(data ? changesFor(data.settings, drafts, problemKeys) : {});
  const dirtyGroups = $derived(dirtyGroupsFor(groups, drafts, problemKeys));
  const changeCount = $derived(Object.keys(allChanges).length);
  const hasChanges = $derived(changeCount > 0);
  const unsavedSummary = $derived(unsavedChangesLabel(changeCount, dirtyGroups.length));

  let lastUnsavedSummary = '';

  $effect(() => {
    dirty = hasChanges;
  });

  $effect(() => {
    const el = hasChanges ? stickySaveBarEl : null;
    if (!el || typeof ResizeObserver === 'undefined') {
      stickyBarHeight = 0;
      return;
    }
    const ro = new ResizeObserver(([entry]) => {
      const next = Math.round(entry.borderBoxSize[0]?.blockSize ?? entry.contentRect.height);
      if (stickyBarHeight !== next) stickyBarHeight = next;
    });
    ro.observe(el);
    return () => {
      ro.disconnect();
      stickyBarHeight = 0;
    };
  });

  $effect(() => {
    const summary = unsavedSummary;
    if (summary === lastUnsavedSummary) return;
    lastUnsavedSummary = summary;
    if (summary) {
      liveAnnouncer.announce(summary, {
        politeness: 'polite',
        channel: 'instance-settings-unsaved',
        throttleMs: 1000
      });
    }
  });

  /** After a save only that group's fields start over: another group's unsaved edits stay. */
  function take(next: InstanceSettings, saved?: SettingsGroup) {
    const fresh = initialDrafts(next.settings);
    const stillChanged = changesFor(
      next.settings,
      drafts,
      new Set(next.problems.flatMap((p) => p.keys))
    );
    for (const previous of data?.settings ?? []) {
      if (
        saved &&
        previous.group !== saved.id &&
        previous.key in stillChanged &&
        previous.key in changesFor([previous], drafts, problemKeys)
      )
        fresh[previous.key] = drafts[previous.key];
    }
    data = next;
    drafts = fresh;
  }

  async function loadSettings() {
    loading = true;
    const previousError = loadError;
    try {
      take(await fetchInstanceSettings());
      loadError = null;
    } catch (err) {
      const nextError =
        err instanceof Error && err.message ? err.message : 'Could not read the instance settings.';
      loadError = nextError;
      // LoadErrorState announces on mount and when detail changes; re-announce explicitly only
      // when a retry fails with the exact same error string while LoadErrorState stays mounted.
      if (previousError === nextError) {
        liveAnnouncer.announce(`Couldn't load instance settings. ${nextError}`, {
          politeness: 'assertive',
          channel: 'instance-settings-load-error'
        });
      }
    } finally {
      loading = false;
    }
  }

  onMount(() => {
    void loadSettings();
  });

  function edited(group: SettingsGroup) {
    if (outcomes[group.id]) delete outcomes[group.id];
  }

  async function saveGroup(
    group: SettingsGroup,
    options: { announce?: boolean } = {}
  ): Promise<'saved' | 'error' | 'skipped'> {
    const { announce = true } = options;
    const values = changesFor(group.settings, drafts, problemKeys);
    if (Object.keys(values).length === 0) return 'skipped';
    saving = group.id;
    try {
      const result = await saveInstanceSettings(values);
      if (result.ok) {
        take(result.settings, group);
        onSaved?.();
        outcomes[group.id] = { saved: true, general: [], byKey: {} };
        if (announce) {
          liveAnnouncer.announce(`Saved ${group.title}.`, {
            politeness: 'polite',
            channel: 'instance-settings-save'
          });
        }
        return 'saved';
      }
      const split = splitErrors(result.errors, group.settings);
      const general = split.general.length > 0 ? split.general : [result.message];
      outcomes[group.id] = { saved: false, general, byKey: split.byKey };
      if (announce) {
        liveAnnouncer.announce(`${group.title}: ${general.join(' ')}`, {
          politeness: 'assertive',
          channel: 'instance-settings-error'
        });
      }
      return 'error';
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Could not save.';
      outcomes[group.id] = {
        saved: false,
        general: [message],
        byKey: {}
      };
      if (announce) {
        liveAnnouncer.announce(`${group.title}: ${message}`, {
          politeness: 'assertive',
          channel: 'instance-settings-error'
        });
      }
      return 'error';
    }
  }

  async function save(group: SettingsGroup) {
    const values = changesFor(group.settings, drafts, problemKeys);
    if (isSaving || Object.keys(values).length === 0) return;
    try {
      await saveGroup(group);
    } finally {
      saving = null;
    }
  }

  function settingsAnchorCandidates(affectedGroupIds: readonly string[]): FocusTargetCandidate[] {
    if (typeof document === 'undefined') return [];
    const candidates: FocusTargetCandidate[] = [];
    for (const groupId of affectedGroupIds) {
      candidates.push(
        () =>
          document
            .getElementById(`instance-group-${groupId}`)
            ?.querySelector<HTMLElement>('input:not(:disabled)') ?? null
      );
    }
    candidates.push(
      () =>
        document.querySelector<HTMLElement>('[data-instance-group] input:not(:disabled)') ?? null
    );
    for (const groupId of affectedGroupIds) {
      candidates.push(
        () =>
          document
            .getElementById(`instance-group-${groupId}`)
            ?.querySelector<HTMLElement>('h2[tabindex="-1"]') ?? null
      );
    }
    candidates.push(
      () => document.querySelector<HTMLElement>('[data-instance-group] h2[tabindex="-1"]') ?? null
    );
    return candidates;
  }

  async function saveAll() {
    if (isSaving || !data) return;
    const pendingIds = dirtyGroups.map((g) => g.id);
    if (pendingIds.length === 0) return;
    const handoff = captureFocusHandoff(stickySaveBarEl);
    savingAll = true;
    let savedCount = 0;
    const failedGroups: string[] = [];
    try {
      for (const groupId of pendingIds) {
        const currentGroup = groups.find((g) => g.id === groupId);
        if (!currentGroup) continue;
        const result = await saveGroup(currentGroup, { announce: false });
        if (result === 'saved') savedCount += 1;
        else if (result === 'error') failedGroups.push(currentGroup.title);
      }
    } finally {
      saving = null;
      savingAll = false;
    }
    if (failedGroups.length > 0) {
      const prefix =
        savedCount > 0 ? `Saved ${savedCount} ${savedCount === 1 ? 'group' : 'groups'}, ` : '';
      liveAnnouncer.announce(`${prefix}Could not save ${failedGroups.join(', ')}.`, {
        politeness: 'assertive',
        channel: 'instance-settings-error'
      });
    } else if (savedCount > 0) {
      liveAnnouncer.announce(
        savedCount === 1
          ? 'Saved instance settings.'
          : `Saved instance settings across ${savedCount} groups.`,
        {
          politeness: 'polite',
          channel: 'instance-settings-save'
        }
      );
    }
    if (!hasChanges) {
      await handoff.moveAfterTick(settingsAnchorCandidates(pendingIds));
    }
  }

  /** Reverts all unsaved edits and staged removals back to the last loaded server state. */
  export function discardAll() {
    if (!data || isSaving) return;
    const hadChanges = hasChanges;
    const pendingIds = dirtyGroups.map((g) => g.id);
    const handoff = captureFocusHandoff(stickySaveBarEl);
    drafts = initialDrafts(data.settings);
    outcomes = {};
    if (hadChanges) {
      liveAnnouncer.announce('Discarded unsaved changes.', {
        politeness: 'polite',
        channel: 'instance-settings-save'
      });
    }
    void handoff.moveAfterTick(settingsAnchorCandidates(pendingIds));
  }

  const fieldId = (key: string) => `instance-${key.replace(/[^a-z0-9]+/gi, '-').toLowerCase()}`;

  // URLs and addresses get their keyboards without type=url/email: a sender may carry a display
  // name ("Music <noreply@example.com>"), which the browser's email type would reject.
  const inputMode = (s: InstanceSettingView) =>
    s.kind === 'url' ? 'url' : s.kind === 'email' ? 'email' : undefined;
</script>

{#snippet pinned(s: InstanceSettingView)}
  {@const pin = s.pinnedBy}
  <FieldRow label={labelOf(s.key)}>
    <p class="text-body min-w-0 font-mono break-all select-text md:text-xs">
      {#if s.kind === 'secret'}
        {s.hasValue ? 'Set' : 'Not set'}
      {:else}
        {s.value || 'Not set'}
      {/if}
    </p>
    {#snippet hint()}
      Set by the server’s environment{#if pin}
        :
        <code class="bg-muted rounded px-1">{pin.variable}</code>
        (or <code class="bg-muted rounded px-1">{pin.configVariable}</code>)
      {/if}. Remove it there to edit this here.
      {#if s.hasSavedValue}
        A value saved here is kept and takes over once the variable is gone.
      {/if}
    {/snippet}
  </FieldRow>
{/snippet}

{#snippet editable(group: SettingsGroup, s: InstanceSettingView)}
  {@const id = fieldId(s.key)}
  {@const draft = drafts[s.key]}
  {@const errors = outcomes[group.id]?.byKey[s.key] ?? []}
  {#snippet remove()}
    <Button
      type="button"
      disabled={isSaving}
      variant="gray"
      class="h-11 shrink-0 rounded-full px-4 md:h-8 md:px-3"
      aria-label={
        draft.clear ? `Undo removing ${labelOf(s.key)}` : `Remove saved ${labelOf(s.key)}`
      }
      onclick={() => {
        draft.clear = !draft.clear;
        draft.text = '';
        edited(group);
      }}
    >
      {draft.clear ? 'Undo' : 'Remove'}
    </Button>
  {/snippet}
  {#if draft}
    {#if s.kind === 'secret'}
      <FieldRow label={labelOf(s.key)} for={id} error={errors}>
        {#snippet hint()}
          {@const source = keySourceOf(s.key)}
          {#if draft.clear}
            Removed when you save.
          {:else if problemKeys.has(s.key)}
            Saved value ignored. Replace or remove it.
          {:else if s.hasValue}
            Set. Enter a new value to replace it.
          {:else}
            Not set.
            {#if source}
              <a
                href={source.href}
                target="_blank"
                rel="noopener noreferrer"
                class="mh-inline-link mh-inline-link-touch"
              >
                {source.label}
              </a>. {source.note}
            {/if}
          {/if}
        {/snippet}
        {#snippet control({ describedBy, invalid })}
          <div class="flex items-center gap-2">
            <Input
              {id}
              busy={isSaving}
              disabled={draft.clear}
              type="password"
              autocomplete="off"
              autocapitalize="off"
              autocorrect="off"
              spellcheck={false}
              enterkeyhint="done"
              placeholder={s.hasValue && !draft.clear ? '••••••••••••' : ''}
              bind:value={drafts[s.key].text}
              oninput={() => edited(group)}
              aria-invalid={invalid}
              aria-describedby={describedBy}
              class="min-w-0 flex-1 font-mono"
            />
            {#if canRemove(s, problemKeys.has(s.key))}
              {@render remove()}
            {/if}
          </div>
        {/snippet}
      </FieldRow>
    {:else}
      <FieldRow
        label={labelOf(s.key)}
        for={id}
        error={errors}
        hint={
          draft.clear
            ? 'Removed when you save.'
            : s.source === 'saved' && s.defaultValue
              ? 'Saved here. Empty it to go back to the default.'
              : undefined
        }
      >
        {#snippet control({ describedBy, invalid })}
          <div class="flex items-center gap-2">
            <Input
              {id}
              busy={isSaving}
              disabled={draft.clear}
              type="text"
              inputmode={inputMode(s)}
              autocomplete="off"
              autocapitalize="off"
              autocorrect="off"
              spellcheck={false}
              enterkeyhint="done"
              placeholder={s.defaultValue || 'Not set'}
              bind:value={drafts[s.key].text}
              oninput={() => edited(group)}
              aria-invalid={invalid}
              aria-describedby={describedBy}
              class="min-w-0 flex-1 font-mono"
            />
            {#if canRemove(s, problemKeys.has(s.key))}
              {@render remove()}
            {/if}
          </div>
        {/snippet}
      </FieldRow>
    {/if}
  {/if}
{/snippet}

{#if loadError}
  <LoadErrorState
    variant="row"
    title="Couldn't load instance settings"
    detail={loadError}
    onRetry={loadSettings}
    retrying={loading}
  />
{:else if !data}
  <div class="flex justify-center py-12">
    <Spinner class="text-muted-foreground size-6" />
  </div>
{:else}
  <div
    class="bg-card text-subheadline text-muted-foreground mx-4 rounded-xl px-4 py-3.5 md:mx-0 md:text-xs"
  >
    Values saved here apply immediately without restarting your server. Values set in
    <code class="bg-muted rounded px-1 font-mono">.env</code> take precedence and appear read-only.
  </div>
  {#each groups as group (group.id)}
    {@const problems = problemsFor(data.problems, group.settings)}
    {@const outcome = outcomes[group.id]}
    {@const changed = Object.keys(changesFor(group.settings, drafts, problemKeys)).length > 0}
    {@const anyEditable = group.settings.some(isEditable)}
    {#snippet footer()}
      <div class="flex flex-col gap-2">
        {#each problems as problem (problem.reason + problem.keys.join())}
          <StatusLine tone="error" role={null}>
            {problem.keys.map(labelOf).join(', ')}: {problem.reason}
          </StatusLine>
        {/each}
        {#if outcome?.saved}
          <StatusLine tone="success" role={null}>Saved.</StatusLine>
        {/if}
        {#each outcome?.general ?? [] as message (message)}
          <StatusLine tone="error" role={null}>{message}</StatusLine>
        {/each}
        {#if group.about}
          <p>{group.about}</p>
        {/if}
      </div>
    {/snippet}

    <GroupedList.Section
      id={`instance-group-${group.id}`}
      data-instance-group={group.id}
      headingLevel={2}
      headerTabIndex={-1}
      header={group.title}
      {footer}
      class="scroll-mt-20"
      contentClass={
        highlightedGroup === group.id
          ? 'ring-2 ring-primary/60 transition-shadow duration-500'
          : 'transition-shadow duration-500'
      }
    >
      {#each group.settings as s (s.key)}
        {#if isEditable(s)}
          {@render editable(group, s)}
        {:else}
          {@render pinned(s)}
        {/if}
      {/each}
      {#if anyEditable}
        <GroupedList.Row
          onclick={() => void save(group)}
          busy={saving === group.id}
          disabled={!changed || (saving !== null && saving !== group.id)}
          aria-label="Save {group.title}"
        >
          <span
            class="text-body md:text-sm {changed && !isSaving
              ? 'text-primary'
              : 'text-muted-foreground-dim'}"
          >
            Save
          </span>
          {#snippet trailing()}
            {#if saving === group.id}
              <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
            {/if}
          {/snippet}
        </GroupedList.Row>
      {/if}
    </GroupedList.Section>
  {/each}

  {#if hasChanges}
    <div
      bind:this={stickySaveBarEl}
      role="region"
      aria-label="Unsaved changes"
      data-slot="instance-sticky-save-bar"
      class="border-separator bg-card/95 sticky bottom-[calc(var(--mh-content-pad,0px)+0.75rem)] z-20 mx-4 rounded-xl border px-4 py-3 shadow-sm backdrop-blur-md motion-reduce:transition-none md:mx-0"
      {@attach glassSurface(barGlass)}
    >
      <div class="flex flex-wrap items-center justify-between gap-3">
        <p class="text-subheadline text-foreground md:text-sm">
          {unsavedSummary}
        </p>
        <div class="flex items-center gap-2">
          <Button
            type="button"
            variant="gray"
            disabled={isSaving}
            onclick={(e) => {
              blurAfterPointerClick(e);
              discardAll();
            }}
          >
            Discard
          </Button>
          <Button
            type="button"
            variant="default"
            busy={savingAll}
            disabled={isSaving && !savingAll}
            onclick={(e) => {
              blurAfterPointerClick(e);
              void saveAll();
            }}
          >
            {#if savingAll}
              <Loader2 class="size-4 animate-spin" aria-hidden="true" />
            {/if}
            Save all
          </Button>
        </div>
      </div>
    </div>
  {/if}
{/if}

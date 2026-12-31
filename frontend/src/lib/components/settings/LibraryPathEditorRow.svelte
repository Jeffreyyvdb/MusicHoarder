<script lang="ts">
  import { untrack } from 'svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import ServerFolderBrowser from '#lib/components/settings/ServerFolderBrowser.svelte';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import {
    fetchInstanceSettings,
    preflightLibraryPaths,
    saveInstanceSettings,
    type InstanceSettingView,
    type LibraryPathsPreflightResponse,
    type PathPreflightView
  } from '#lib/api-client.ts';
  import { formatFileSize } from '#lib/formatters.ts';
  import {
    AlertTriangle,
    CheckCircle2,
    FolderOpen,
    Loader2,
    Lock,
    Save,
    XCircle
  } from '@lucide/svelte';

  type PathRole = 'source' | 'destination' | 'download';

  type Props = {
    role: PathRole;
    label: string;
    settingKey:
      | 'MusicEnricher:SourceDirectory'
      | 'MusicEnricher:DestinationDirectory'
      | 'MusicEnricher:DownloadDirectory';
    currentValue: string | null | undefined;
    isAdmin: boolean;
    onSaved?: (newValue: string) => void;
  };

  const { role, label, settingKey, currentValue, isAdmin, onSaved }: Props = $props();

  let setting = $state<InstanceSettingView | null>(null);
  let draft = $state(untrack(() => currentValue ?? ''));
  let browserOpen = $state(false);
  let preflight = $state<LibraryPathsPreflightResponse | null>(null);
  let preflightLoading = $state(false);
  let saving = $state(false);
  let feedback = $state<{ tone: 'success' | 'error'; message: string } | null>(null);
  let loadedMeta = $state(false);

  const isPinned = $derived(setting?.source === 'environment');
  const effectiveValue = $derived(setting?.value ?? currentValue ?? '');
  const dirty = $derived(draft.trim() !== effectiveValue.trim());

  const roleHealth = $derived<PathPreflightView | null>(
    preflight
      ? role === 'source'
        ? preflight.source
        : role === 'destination'
          ? preflight.destination
          : preflight.download
      : null
  );

  $effect(() => {
    if (!isAdmin) return;
    let cancelled = false;
    void (async () => {
      try {
        const res = await fetchInstanceSettings();
        if (cancelled) return;
        const found = res.settings.find((s) => s.key === settingKey) ?? null;
        setting = found;
        if (found?.value && !dirty) {
          draft = found.value;
        }
        loadedMeta = true;
      } catch {
        if (!cancelled) loadedMeta = true;
      }
    })();
    return () => {
      cancelled = true;
    };
  });

  $effect(() => {
    if (!loadedMeta && currentValue && !draft) {
      draft = currentValue;
    }
  });

  async function runPreflight(candidatePath: string) {
    if (!isAdmin || !candidatePath.trim()) return;
    preflightLoading = true;
    try {
      const payload =
        role === 'source'
          ? { sourceDirectory: candidatePath.trim() }
          : role === 'destination'
            ? { destinationDirectory: candidatePath.trim() }
            : { downloadDirectory: candidatePath.trim() };
      preflight = await preflightLibraryPaths(payload);
    } catch {
      preflight = null;
    } finally {
      preflightLoading = false;
    }
  }

  async function handleSave() {
    if (!isAdmin || isPinned || saving || !dirty) return;
    saving = true;
    feedback = null;
    try {
      const res = await saveInstanceSettings({ [settingKey]: draft.trim() });
      if (!res.ok) {
        const firstErr = res.errors[0]?.message ?? res.message;
        feedback = { tone: 'error', message: firstErr };
        return;
      }
      const updated = res.settings.settings.find((s) => s.key === settingKey) ?? null;
      if (updated) {
        setting = updated;
        draft = updated.value ?? draft.trim();
      }
      feedback = { tone: 'success', message: 'Folder updated and verified.' };
      browserOpen = false;
      onSaved?.(draft.trim());
      void runPreflight(draft.trim());
    } catch (err) {
      feedback = {
        tone: 'error',
        message: err instanceof Error ? err.message : 'Failed to save folder.'
      };
    } finally {
      saving = false;
    }
  }

  function handleBrowseSelect(selected: string) {
    draft = selected;
    browserOpen = false;
    feedback = null;
    void runPreflight(selected);
  }
</script>

<GroupedList.Row {label}>
  {#if !isAdmin}
    <span class="text-subheadline text-muted-foreground font-mono break-all select-text md:text-xs">
      {currentValue || 'Not set'}
    </span>
  {:else if isPinned}
    <div class="flex flex-col items-end gap-1 text-right">
      <span
        class="text-subheadline text-muted-foreground font-mono break-all select-text md:text-xs"
      >
        {effectiveValue || 'Not set'}
      </span>
      <Badge variant="secondary" class="gap-1 font-mono text-xs">
        <Lock class="size-3" aria-hidden="true" />
        Pinned by
        {setting?.pinnedBy?.variable ?? setting?.pinnedBy?.configVariable ?? 'environment'}
      </Badge>
    </div>
  {:else}
    <div class="flex w-full max-w-md flex-col gap-2">
      <div class="flex items-center gap-1.5">
        <Input
          type="text"
          bind:value={draft}
          aria-label={label}
          class="h-8 font-mono text-xs"
          placeholder={setting?.defaultValue ?? '/music'}
          onblur={() => void runPreflight(draft)}
        />
        <Button
          type="button"
          variant="outline"
          size="sm"
          class="h-8 shrink-0 px-2.5"
          onclick={() => (browserOpen = !browserOpen)}
        >
          <FolderOpen class="mr-1.5 size-3.5" aria-hidden="true" />
          Browse
        </Button>
        {#if dirty}
          <Button
            type="button"
            size="sm"
            class="h-8 shrink-0 px-2.5"
            busy={saving}
            disabled={!!preflight?.activeJobs.anyBlocking || !!preflight?.overlapError}
            onclick={() => void handleSave()}
          >
            {#if saving}
              <Loader2 class="mr-1.5 size-3.5 animate-spin" aria-hidden="true" />
            {:else}
              <Save class="mr-1.5 size-3.5" aria-hidden="true" />
            {/if}
            Save
          </Button>
        {/if}
      </div>

      {#if preflightLoading}
        <div class="text-muted-foreground flex items-center gap-1.5 text-xs">
          <Loader2 class="size-3 animate-spin" aria-hidden="true" />
          <span>Checking folder access…</span>
        </div>
      {:else if roleHealth}
        <div class="flex flex-wrap items-center gap-2 text-xs">
          {#if roleHealth.error}
            <span class="text-destructive-text inline-flex items-center gap-1">
              <XCircle class="size-3.5 shrink-0" aria-hidden="true" />
              {roleHealth.error}
            </span>
          {:else}
            <span class="inline-flex items-center gap-1 text-emerald-400">
              <CheckCircle2 class="size-3.5 shrink-0" aria-hidden="true" />
              {role === 'source'
                ? roleHealth.readable
                  ? 'Readable'
                  : 'Not readable'
                : roleHealth.writable
                  ? 'Writable'
                  : 'Read-only'}
            </span>
            {#if role === 'source' && roleHealth.sampleAudioCount !== null}
              <span class="text-muted-foreground">
                · {roleHealth.sampleAudioCount.toLocaleString()}{roleHealth.sampleAudioCountCapped
                  ? '+'
                  : ''}
                audio files
              </span>
            {/if}
            {#if roleHealth.freeSpaceBytes !== null}
              <span class="text-muted-foreground">
                · {formatFileSize(roleHealth.freeSpaceBytes)} free
              </span>
            {/if}
          {/if}
        </div>
      {/if}

      {#if preflight?.overlapError}
        <StatusLine tone="error">{preflight.overlapError}</StatusLine>
      {/if}

      {#if preflight?.activeJobs.anyBlocking}
        <div class="flex items-center gap-1.5 text-xs text-amber-400">
          <AlertTriangle class="size-3.5 shrink-0" aria-hidden="true" />
          <span>
            A {preflight.activeJobs.scanRunning ? 'scan' : 'library build'} is running. Wait for it
            to finish before changing folders.
          </span>
        </div>
      {/if}

      {#if feedback}
        <StatusLine tone={feedback.tone}>{feedback.message}</StatusLine>
      {/if}

      {#if browserOpen}
        <div class="mt-1 h-[360px]">
          <ServerFolderBrowser
            targetLabel={label}
            initialPath={draft || effectiveValue}
            selectedPath={draft}
            onSelect={handleBrowseSelect}
            onClose={() => (browserOpen = false)}
          />
        </div>
      {/if}
    </div>
  {/if}
</GroupedList.Row>

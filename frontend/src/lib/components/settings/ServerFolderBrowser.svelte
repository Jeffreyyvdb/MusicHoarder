<script lang="ts">
  import { Button } from '#lib/components/ui/button/index.ts';
  import {
    browseLibraryPaths,
    type DirectoryBrowseResponse,
    type DirectoryEntryView
  } from '#lib/api-client.ts';
  import {
    AlertCircle,
    ArrowUp,
    Check,
    ChevronRight,
    Folder,
    FolderOpen,
    HardDrive,
    Loader2,
    RefreshCw
  } from '@lucide/svelte';

  type Props = {
    /** Human-readable label of the target field being browsed, e.g. "Source music folder". */
    targetLabel: string;
    /** Initial path to browse (falls back to server default when blank or missing). */
    initialPath?: string | null;
    /** Currently selected path in the parent form, highlighted when visible. */
    selectedPath?: string | null;
    /** Called when the user confirms a folder selection. */
    onSelect: (path: string) => void;
    /** Optional close callback when rendered inside a modal/drawer. */
    onClose?: () => void;
  };

  const {
    targetLabel,
    initialPath = null,
    selectedPath = null,
    onSelect,
    onClose
  }: Props = $props();

  let data = $state<DirectoryBrowseResponse | null>(null);
  let loading = $state(true);
  let error = $state<string | null>(null);
  let highlightedPath = $state<string | null>(null);
  let loadSeq = 0;

  async function loadDirectory(path?: string | null) {
    const seq = ++loadSeq;
    loading = true;
    error = null;
    try {
      const res = await browseLibraryPaths(path?.trim() || undefined);
      if (seq !== loadSeq) return;
      data = res;
      highlightedPath = res.currentPath;
    } catch (err) {
      if (seq !== loadSeq) return;
      // If a typed path does not exist yet, fall back once to the server's default root so the
      // user can still browse from a valid parent directory.
      if (path) {
        try {
          const fallback = await browseLibraryPaths();
          if (seq !== loadSeq) return;
          data = fallback;
          highlightedPath = fallback.currentPath;
          error =
            err instanceof Error
              ? `${err.message} Showing ${fallback.currentPath} instead.`
              : `Could not open ${path}. Showing ${fallback.currentPath} instead.`;
          return;
        } catch {
          // fall through to show original error
        }
      }
      error = err instanceof Error ? err.message : 'Unable to browse server directories.';
    } finally {
      if (seq === loadSeq) loading = false;
    }
  }

  $effect(() => {
    const target = initialPath;
    void loadDirectory(target);
  });

  const activeSelection = $derived(highlightedPath ?? data?.currentPath ?? selectedPath ?? '');

  function handleEntryClick(entry: DirectoryEntryView) {
    highlightedPath = entry.path;
  }

  function handleEntryOpen(entry: DirectoryEntryView) {
    void loadDirectory(entry.path);
  }

  function handleConfirm() {
    if (!activeSelection) return;
    onSelect(activeSelection);
  }
</script>

<div
  role="region"
  class="bg-card border-border flex h-full flex-col overflow-hidden rounded-2xl border shadow-sm"
  aria-label="Server directory browser"
>
  <!-- Picker header -->
  <div class="border-border flex items-center justify-between gap-2 border-b px-4 py-3">
    <div class="min-w-0">
      <div class="text-muted-foreground text-xs font-medium tracking-wide uppercase">
        Server folder browser
      </div>
      <div class="text-foreground truncate text-sm font-medium">
        Selecting: <span class="text-primary">{targetLabel}</span>
      </div>
    </div>
    <div class="flex shrink-0 items-center gap-1">
      <Button
        type="button"
        variant="ghost"
        size="sm"
        class="h-8 px-2"
        disabled={loading || !data?.parentPath}
        onclick={() => data?.parentPath && void loadDirectory(data.parentPath)}
        title="Go up one folder"
      >
        <ArrowUp class="size-4" aria-hidden="true" />
        <span class="sr-only">Up</span>
      </Button>
      <Button
        type="button"
        variant="ghost"
        size="sm"
        class="h-8 px-2"
        disabled={loading}
        onclick={() => void loadDirectory(data?.currentPath ?? initialPath)}
        title="Refresh folder listing"
      >
        <RefreshCw class={loading ? 'size-4 animate-spin' : 'size-4'} aria-hidden="true" />
        <span class="sr-only">Refresh</span>
      </Button>
    </div>
  </div>

  <!-- Breadcrumb bar -->
  {#if data && data.breadcrumbs.length > 0}
    <nav
      aria-label="Directory path"
      class="bg-muted border-border flex flex-wrap items-center gap-1 border-b px-3.5 py-2 text-xs"
    >
      <HardDrive class="text-muted-foreground mr-1 size-3.5 shrink-0" aria-hidden="true" />
      {#each data.breadcrumbs as crumb, i (crumb.path)}
        {#if i > 0}
          <ChevronRight class="text-muted-foreground size-3 shrink-0" aria-hidden="true" />
        {/if}
        <button
          type="button"
          class={
            i === data.breadcrumbs.length - 1
              ? 'mh-target-min text-foreground cursor-pointer rounded px-1.5 py-0.5 font-mono font-medium'
              : 'mh-target-min text-muted-foreground hover:text-foreground hover:bg-accent cursor-pointer rounded px-1.5 py-0.5 font-mono transition-colors'
          }
          onclick={() => void loadDirectory(crumb.path)}
        >
          {crumb.label}
        </button>
      {/each}
    </nav>
  {/if}

  <!-- Warning / error notice -->
  {#if error}
    <div
      class="border-destructive/30 bg-destructive/10 text-destructive-text flex items-start gap-2 border-b px-3.5 py-2.5 text-xs"
      role="alert"
    >
      <AlertCircle class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
      <span>{error}</span>
    </div>
  {/if}

  <!-- Directory list -->
  <div class="min-h-[240px] flex-1 overflow-y-auto p-2">
    {#if loading && !data}
      <div class="text-muted-foreground flex h-48 items-center justify-center gap-2 text-sm">
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
        <span>Loading server folders…</span>
      </div>
    {:else if data && data.entries.length === 0}
      <div
        class="text-muted-foreground flex h-48 flex-col items-center justify-center gap-1.5 px-4 text-center text-sm"
      >
        <FolderOpen class="size-7 opacity-40" aria-hidden="true" />
        <p class="text-foreground font-medium">No subfolders here</p>
        <p class="text-xs">
          You can still select <span class="font-mono">{data.currentPath}</span> below.
        </p>
      </div>
    {:else if data}
      <ul class="space-y-0.5" role="listbox" aria-label="Subdirectories">
        {#each data.entries as entry (entry.path)}
          {@const isSelected = activeSelection === entry.path}
          <li role="option" aria-selected={isSelected}>
            <div
              class={
                isSelected
                  ? 'bg-primary/15 border-primary/40 flex items-center justify-between gap-2 rounded-lg border px-2.5 py-2 transition-colors'
                  : 'hover:bg-muted flex items-center justify-between gap-2 rounded-lg border border-transparent px-2.5 py-2 transition-colors'
              }
            >
              <button
                type="button"
                class="mh-target-min flex min-w-0 flex-1 cursor-pointer items-center gap-2.5 text-left"
                onclick={() => handleEntryClick(entry)}
                ondblclick={() => handleEntryOpen(entry)}
              >
                {#if isSelected}
                  <FolderOpen class="text-primary size-4 shrink-0" aria-hidden="true" />
                {:else}
                  <Folder class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
                {/if}
                <span class="text-foreground truncate text-sm">{entry.name}</span>
              </button>
              <button
                type="button"
                class="text-muted-foreground hover:text-foreground hover:bg-muted inline-flex cursor-pointer items-center gap-1 rounded px-2 py-1 text-xs transition-colors"
                onclick={() => handleEntryOpen(entry)}
                title={`Open ${entry.name}`}
              >
                <span>Open</span>
                <ChevronRight class="size-3.5" aria-hidden="true" />
              </button>
            </div>
          </li>
        {/each}
      </ul>
    {/if}
  </div>

  <!-- Footer with active path preview + confirm button -->
  <div class="bg-muted border-border flex flex-col gap-2.5 border-t px-4 py-3">
    <div class="min-w-0">
      <div class="text-muted-foreground text-xs font-medium tracking-wide uppercase">
        Selected path
      </div>
      <div class="text-foreground truncate font-mono text-xs" title={activeSelection}>
        {activeSelection || '—'}
      </div>
    </div>
    <div class="flex items-center justify-end gap-2">
      {#if onClose}
        <Button type="button" variant="ghost" size="sm" onclick={onClose}>Cancel</Button>
      {/if}
      <Button type="button" size="sm" disabled={!activeSelection} onclick={handleConfirm}>
        <Check class="mr-1.5 size-3.5" aria-hidden="true" />
        Use this folder
      </Button>
    </div>
  </div>
</div>

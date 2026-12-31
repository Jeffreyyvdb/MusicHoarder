<script lang="ts">
  import { Check, FileUp, Loader2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    previewPlaylistImport,
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    type PlaylistImportPreview,
    type PlaylistImportResult
  } from '#lib/api-client.ts';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { playlistImportBulkSelectionAnnouncement } from '#lib/announcements.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';
  import { importListDialog } from '#lib/stores/import-list-dialog.svelte.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    areAllImportTracksSelected,
    countSelectedImportTracks,
    createPlaylistImportPreviewController,
    excludeAllImportTracks,
    formatMatchReason,
    importPlan,
    importResultLines,
    leftOutMessage,
    toggleImportExclusion
  } from './playlist-import-state.ts';

  // The iPhone app adds no music: there this stays the playlist file import, matched only.
  const m3uOnly = !offersMusicSources();
  const title = m3uOnly ? 'Import M3U Playlist' : 'Import a list';

  let fileInput = $state<HTMLInputElement | null>(null);
  let nameInput = $state<HTMLInputElement | null>(null);
  let sheetBodyEl = $state<HTMLDivElement | null>(null);
  let selectFileBtn = $state<HTMLButtonElement | null>(null);
  let changeFileBtn = $state<HTMLButtonElement | null>(null);

  let preview = $state<PlaylistImportPreview | null>(null);
  let playlistName = $state('');
  let file = $state<File | null>(null);
  let excluded = $state<Set<number>>(new Set());
  let request = $state(true);
  let result = $state<PlaylistImportResult | null>(null);
  let parsing = $state(false);
  let importing = $state(false);
  let dragging = $state(false);
  let error = $state<string | null>(null);

  const errorId = $props.id();

  const previewController = createPlaylistImportPreviewController({
    m3uOnly,
    isOpen: () => importListDialog.isOpen,
    setParsing: (value) => {
      parsing = value;
    },
    setError: (value) => {
      error = value;
    },
    setFile: (value) => {
      file = value;
    },
    setRequest: (value) => {
      request = value;
    },
    setPreview: (value) => {
      preview = value;
    },
    setPlaylistName: (value) => {
      playlistName = value;
    },
    setExcluded: (value) => {
      excluded = value;
    },
    announce: (message) => {
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'playlist-import-status'
      });
    },
    previewImport: previewPlaylistImport,
    captureFocusHandoff: () => {
      const handoff = captureFocusHandoff([sheetBodyEl, fileInput]);
      return {
        moveAfterTick: (succeeded) => {
          void handoff.moveAfterTick(
            succeeded
              ? [() => nameInput, () => selectFileBtn]
              : [() => selectFileBtn, () => changeFileBtn, () => nameInput]
          );
        }
      };
    }
  });

  let wasOpen = false;
  $effect(() => {
    if (!importListDialog.isOpen) {
      previewController.cancel();
      wasOpen = false;
      return;
    }
    if (!wasOpen) {
      previewController.cancel();
      preview = null;
      playlistName = '';
      file = null;
      excluded = new Set();
      request = true;
      result = null;
      parsing = false;
      importing = false;
      dragging = false;
      error = null;
      songsStore.revalidate();
    }
    wasOpen = true;
  });

  $effect(() => () => {
    previewController.cancel();
  });

  const offersRequest = $derived(
    preview != null && preview.canRequest && canRequestMusic(page.data.user)
  );
  const wantsRequest = $derived(offersRequest && request);
  const plan = $derived(preview ? importPlan(preview, excluded.size, wantsRequest) : null);
  const selectedCount = $derived(
    preview ? countSelectedImportTracks(preview.matchedCount, excluded.size) : 0
  );
  const allMatchedSelected = $derived(
    preview ? areAllImportTracksSelected(preview.matched, excluded) : false
  );
  const onePlaylist = $derived(preview?.suggestedName != null);
  const canImport = $derived(
    !parsing &&
      !importing &&
      plan?.canImport === true &&
      (!onePlaylist || playlistName.trim().length > 0)
  );
  const importLabel = $derived(plan?.actionLabel ?? 'Import');

  function openFilePicker(): void {
    if (importing) return;
    if (fileInput) {
      fileInput.value = '';
      fileInput.click();
    }
  }

  function handleFileChange(event: Event): void {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    if (file) {
      void previewController.processFile(file);
    }
  }

  function handleDrop(event: DragEvent): void {
    event.preventDefault();
    dragging = false;
    if (importing) return;
    const file = event.dataTransfer?.files?.[0];
    if (file) {
      void previewController.processFile(file);
    }
  }

  function handleToggleTrack(sourceIndex: number): void {
    if (importing) return;
    excluded = toggleImportExclusion(excluded, sourceIndex);
  }

  function handleToggleAllTracks(): void {
    if (importing || !preview || preview.matched.length === 0) return;
    const nextExcluded = allMatchedSelected
      ? excludeAllImportTracks(preview.matched)
      : new Set<number>();
    excluded = nextExcluded;
    liveAnnouncer.announce(
      playlistImportBulkSelectionAnnouncement(
        countSelectedImportTracks(preview.matchedCount, nextExcluded.size),
        preview.matchedCount
      ),
      {
        politeness: 'polite',
        channel: 'playlist-import-status'
      }
    );
  }

  function openPlaylist(id: number): void {
    importListDialog.isOpen = false;
    void goto(`/playlists/${id}`);
  }

  async function handleImport(): Promise<void> {
    if (!canImport || !file) return;
    importing = true;
    error = null;
    try {
      const done = await playlistsStore.importPlaylist(file, {
        name: playlistName.trim(),
        request: wantsRequest,
        excluded: [...excluded]
      });
      if (!wantsRequest && done.playlistIds.length === 1) {
        openPlaylist(done.playlistIds[0]);
        return;
      }
      result = done;
      liveAnnouncer.announce(importResultLines(done).join(' '), {
        politeness: 'polite',
        channel: 'playlist-import-status'
      });
    } catch (err) {
      error = err instanceof Error ? err.message : 'Could not import the file.';
    } finally {
      importing = false;
    }
  }
</script>

<input
  bind:this={fileInput}
  type="file"
  accept={
    m3uOnly
      ? '.m3u,.m3u8,audio/x-mpegurl,application/vnd.apple.mpegurl'
      : '.json,.csv,.m3u,.m3u8,application/json,text/csv,audio/x-mpegurl,application/vnd.apple.mpegurl'
  }
  class="sr-only"
  tabindex={-1}
  aria-hidden="true"
  onchange={handleFileChange}
/>

<BottomSheet.Root
  bind:open={importListDialog.isOpen}
  {title}
  class="md:max-w-[540px]"
  onOpenAutoFocus={(e) => {
    if (preview && nameInput) {
      e.preventDefault();
      nameInput.focus();
    }
  }}
>
  {#snippet leading()}
    {#if result == null}
      <BottomSheet.Action onclick={() => (importListDialog.isOpen = false)} disabled={importing}>
        Cancel
      </BottomSheet.Action>
    {/if}
  {/snippet}

  {#snippet trailing()}
    {#if result != null}
      <BottomSheet.Action prominent onclick={() => (importListDialog.isOpen = false)}>
        Done
      </BottomSheet.Action>
    {:else}
      <BottomSheet.Action prominent onclick={() => void handleImport()} disabled={!canImport}>
        {#if importing}
          <Loader2 class="size-4 animate-spin" aria-hidden="true" />
        {/if}
        {importLabel}
      </BottomSheet.Action>
    {/if}
  {/snippet}

  <div bind:this={sheetBodyEl} class="flex flex-col gap-4 pt-1 pb-2">
    {#if result != null}
      <GroupedList.Section>
        {#each importResultLines(result) as line (line)}
          <GroupedList.Row>
            <span class="text-body py-0.5 md:text-sm">{line}</span>
          </GroupedList.Row>
        {/each}
        {#if result.playlistIds.length === 1}
          {@const playlistId = result.playlistIds[0]}
          <GroupedList.Row onclick={() => openPlaylist(playlistId)}>
            <span class="text-body text-primary md:text-sm">Open playlist</span>
          </GroupedList.Row>
        {/if}
      </GroupedList.Section>
    {:else if preview == null}
      <GroupedList.Section
        footer={
          error ??
          (m3uOnly
            ? 'Export a .m3u or .m3u8 playlist from Navidrome, Plex, or Jellyfin (max 5 MB, 2,000 tracks).'
            : 'Up to 12 MB and 10,000 songs. M3U files: up to 5 MB and 2,000 songs.')
        }
        footerId={error ? errorId : undefined}
        footerRole={error ? 'alert' : undefined}
      >
        <div
          role="region"
          aria-label="File upload"
          ondragover={(e) => {
            e.preventDefault();
            dragging = true;
          }}
          ondragleave={() => (dragging = false)}
          ondrop={handleDrop}
          class={cn(
            'flex flex-col items-center gap-3 px-6 py-8 text-center transition-colors',
            dragging && 'bg-accent'
          )}
        >
          {#if parsing}
            <Loader2 class="text-primary size-7 animate-spin" aria-hidden="true" />
            <p class="text-subheadline text-muted-foreground" role="status" aria-live="off">
              Reading the file…
            </p>
          {:else}
            <span
              aria-hidden="true"
              class="bg-muted text-foreground flex size-11 items-center justify-center rounded-xl"
            >
              <FileUp class="size-5" />
            </span>
            <div class="space-y-1">
              <p class="text-body text-foreground font-medium md:text-sm">
                {m3uOnly ? 'Choose an M3U or M3U8 file' : 'Choose a JSON, CSV or M3U file'}
              </p>
              <p class="text-footnote text-muted-foreground">
                Matches tracks against your library before importing.
              </p>
            </div>
            <button
              bind:this={selectFileBtn}
              type="button"
              onclick={openFilePicker}
              class="bg-primary text-primary-foreground hover:bg-primary/90 focus-visible:ring-ring mt-1 inline-flex h-9 items-center gap-1.5 rounded-lg px-4 text-sm font-semibold transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            >
              <FileUp class="size-4" aria-hidden="true" />
              Select file
            </button>
          {/if}
        </div>
      </GroupedList.Section>

      {#if !m3uOnly}
        <GroupedList.Section header="Where to get a file">
          <GroupedList.Row
            label="Spotify"
            sublabel="Download your data on the privacy page. Unzip it. Choose YourLibrary.json or a Playlist file."
          />
          <GroupedList.Row
            label="Apple Music, Tidal and others"
            sublabel="Export a CSV file with TuneMyMusic or Soundiiz."
          />
          <GroupedList.Row
            label="Navidrome, Plex and Jellyfin"
            sublabel="Export a playlist as an M3U file."
          />
        </GroupedList.Section>
      {/if}
    {:else}
      <!-- 1. Playlist Name & Source File Grouped Card -->
      <GroupedList.Section
        footer={error ?? undefined}
        footerId={error ? errorId : undefined}
        footerRole={error ? 'alert' : undefined}
      >
        {#if onePlaylist}
          <GroupedList.Row>
            <input
              bind:this={nameInput}
              bind:value={playlistName}
              type="text"
              maxlength={200}
              autocapitalize="sentences"
              autocomplete="off"
              enterkeyhint="done"
              aria-label="Playlist name"
              aria-invalid={Boolean(error)}
              aria-describedby={error ? errorId : undefined}
              placeholder="Playlist name"
              class="placeholder:text-muted-foreground text-body w-full min-w-0 bg-transparent py-2.5 focus-visible:outline-hidden md:py-1.5 md:text-sm"
              onkeydown={(e) => {
                if (isSubmitEnter(e)) {
                  e.preventDefault();
                  void handleImport();
                }
              }}
            />
          </GroupedList.Row>
        {/if}
        <GroupedList.Row>
          <div class="flex min-w-0 items-center justify-between gap-3 py-0.5">
            <span class="text-subheadline text-muted-foreground truncate md:text-sm">
              {preview.fileName} · {preview.totalEntries}
              {preview.totalEntries === 1 ? 'entry' : 'entries'}
              {#if preview.duplicateCount > 0}
                · {preview.duplicateCount}
                {preview.duplicateCount === 1 ? 'duplicate' : 'duplicates'} skipped
              {/if}
              {#if preview.skippedCount > 0}
                · {preview.skippedCount} not songs
              {/if}
            </span>
            <button
              bind:this={changeFileBtn}
              type="button"
              onclick={openFilePicker}
              disabled={importing}
              aria-busy={parsing}
              class="text-primary focus-visible:ring-ring min-h-6 shrink-0 rounded px-1.5 text-sm font-semibold transition-colors hover:underline focus-visible:ring-2 focus-visible:outline-hidden disabled:opacity-50"
            >
              {#if parsing}
                Loading…
              {:else}
                Change file
              {/if}
            </button>
          </div>
        </GroupedList.Row>
      </GroupedList.Section>

      {#if offersRequest}
        <GroupedList.Section
          footer={
            wantsRequest && preview.leftOutCount > 0
              ? leftOutMessage(preview.leftOutCount)
              : (plan?.nothingToRequest ?? undefined)
          }
        >
          <GroupedList.Row
            label="Request missing songs"
            sublabel={
              wantsRequest
                ? `${preview.requestCount.toLocaleString()} to request` +
                  (preview.alreadyRequestedCount > 0
                    ? ` · ${preview.alreadyRequestedCount.toLocaleString()} already requested`
                    : '')
                : 'Only songs you already have are added.'
            }
          >
            {#snippet trailing()}
              <Switch
                bind:checked={request}
                disabled={importing}
                aria-label="Request missing songs"
              />
            {/snippet}
          </GroupedList.Row>
        </GroupedList.Section>
      {/if}

      {#if preview.playlists.length > 0}
        <GroupedList.Section
          header={`Playlists (${preview.playlists.length})`}
          contentClass="max-h-[180px] overflow-y-auto"
        >
          {#each preview.playlists as list (list.name)}
            <GroupedList.Row
              label={list.name}
              value={`${list.matchedCount.toLocaleString()} of ${list.trackCount.toLocaleString()}`}
            />
          {/each}
        </GroupedList.Section>
      {:else if !plan?.makesPlaylist && !wantsRequest}
        <p class="text-footnote text-muted-foreground px-4">
          This file has no playlist, so there is nothing to add.
        </p>
      {/if}

      <!-- 2. Matched in library: nothing to check when every song is requested -->
      {#if preview.matchedCount > 0 || !wantsRequest}
        <GroupedList.Section
          footer={
            preview.matchedCount > preview.matched.length
              ? `The first ${preview.matched.length} are shown. The rest are imported too.`
              : undefined
          }
          contentClass={preview.matched.length > 0 ? 'max-h-[260px] overflow-y-auto' : undefined}
        >
          {#snippet header()}
            <div class="flex items-center justify-between gap-2">
              <span>
                {#if preview && preview.matchedCount > 0}
                  Matched in library ({selectedCount} of {preview.matchedCount})
                {:else}
                  Matched in library (0)
                {/if}
              </span>
              {#if preview && preview.matchedCount > 0 && preview.matched.length > 0}
                <button
                  type="button"
                  onclick={handleToggleAllTracks}
                  disabled={importing}
                  class="text-primary focus-visible:ring-ring -my-1 -mr-1.5 inline-flex min-h-6 shrink-0 items-center rounded px-1.5 text-sm font-semibold transition-colors hover:underline focus-visible:ring-2 focus-visible:outline-hidden disabled:opacity-50"
                >
                  {allMatchedSelected ? 'Deselect all' : 'Select all'}
                </button>
              {/if}
            </div>
          {/snippet}
          {#if preview.matched.length === 0}
            <GroupedList.Row
              label="No tracks matched your library"
              sublabel="Check that the songs in this playlist are indexed and visible to your account."
            />
          {:else}
            <ul aria-label="Matched library tracks">
              {#each preview.matched as track, index (track.sourceIndex)}
                {@const isSelected = !excluded.has(track.sourceIndex)}
                {@const librarySong = songsStore.songsById.get(track.songId)}
                {@const reasonLabel = formatMatchReason(track.matchReason)}
                <li
                  class={cn(
                    'relative',
                    index < preview.matched.length - 1 &&
                      "after:bg-separator after:absolute after:right-0 after:bottom-0 after:left-4 after:h-(--hairline) after:content-['']"
                  )}
                >
                  <button
                    type="button"
                    role="checkbox"
                    aria-checked={isSelected}
                    aria-label={`${track.title}, ${track.artist}, ${reasonLabel}`}
                    disabled={importing}
                    onclick={() => handleToggleTrack(track.sourceIndex)}
                    class={cn(
                      'hover:bg-accent active:bg-accent focus-visible:ring-ring flex w-full cursor-pointer items-center gap-3 px-4 py-2 text-left transition-colors duration-100 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset',
                      importing && 'cursor-not-allowed'
                    )}
                  >
                    <span
                      aria-hidden="true"
                      class={cn(
                        'grid size-[18px] shrink-0 place-items-center rounded-full border transition-colors',
                        isSelected
                          ? 'border-primary bg-primary text-primary-foreground'
                          : 'border-muted-foreground-dim bg-transparent'
                      )}
                    >
                      {#if isSelected}
                        <Check class="size-3" strokeWidth={3} />
                      {/if}
                    </span>

                    <Cover
                      artist={track.artist}
                      title={track.album ?? track.title}
                      coverUrl={librarySong ? rowCoverUrlForSong(librarySong) : null}
                      fallbackUrl={librarySong ? rowCoverFallbackForSong(librarySong) : null}
                      size={36}
                      corner={6}
                      dprCap={3}
                      class="shrink-0"
                    />

                    <div class="min-w-0 flex-1">
                      <p class="text-body text-foreground truncate font-semibold md:text-sm">
                        {track.title}
                      </p>
                      <p class="text-footnote text-muted-foreground truncate">
                        {track.artist}
                      </p>
                    </div>

                    <span class="text-footnote text-muted-foreground shrink-0">
                      {reasonLabel}
                    </span>

                    <span
                      class="text-footnote text-muted-foreground w-10 shrink-0 text-right tabular-nums"
                    >
                      {formatDuration(track.durationSeconds)}
                    </span>
                  </button>
                </li>
              {/each}
            </ul>
          {/if}
        </GroupedList.Section>
      {/if}

      <!-- 3. Not in library -->
      {#if preview.unmatchedCount > 0}
        <GroupedList.Section
          header={`Not in library (${preview.unmatchedCount})`}
          footer={
            preview.unmatchedCount > preview.unmatched.length
              ? `The first ${preview.unmatched.length} are shown.`
              : wantsRequest
                ? undefined
                : 'Unmatched tracks will be skipped.'
          }
          contentClass="max-h-[180px] overflow-y-auto"
        >
          {#each preview.unmatched as entry (entry.sourceIndex)}
            <GroupedList.Row>
              <span class="text-subheadline text-muted-foreground truncate py-0.5 md:text-sm">
                {entry.displayText}
              </span>
            </GroupedList.Row>
          {/each}
        </GroupedList.Section>
      {/if}
    {/if}
  </div>
</BottomSheet.Root>

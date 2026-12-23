<script lang="ts">
  import { Check, FileUp, Loader2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    previewPlaylistImport,
    rowCoverFallbackForSong,
    rowCoverUrlForSong,
    type LibraryPlaylist,
    type PlaylistImportPreview
  } from '#lib/api-client.ts';
  import { playlistImportPreviewAnnouncement } from '#lib/announcements.ts';
  import { formatDuration } from '#lib/formatters.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    formatImportActionLabel,
    formatMatchReason,
    initialSelectedSongIds,
    orderedSelectedSongIds,
    toggleImportSelection,
    validatePlaylistImportFile
  } from './playlist-import-state.ts';

  type Props = {
    open?: boolean;
    onimported?: (playlist: LibraryPlaylist) => void;
  };

  let { open = $bindable(false), onimported }: Props = $props();

  let fileInput = $state<HTMLInputElement | null>(null);
  let nameInput = $state<HTMLInputElement | null>(null);
  let sheetBodyEl = $state<HTMLDivElement | null>(null);
  let selectFileBtn = $state<HTMLButtonElement | null>(null);
  let changeFileBtn = $state<HTMLButtonElement | null>(null);

  let preview = $state<PlaylistImportPreview | null>(null);
  let playlistName = $state('');
  let selectedIds = $state<Set<number>>(new Set());
  let parsing = $state(false);
  let importing = $state(false);
  let dragging = $state(false);
  let error = $state<string | null>(null);

  const errorId = $props.id();

  let wasOpen = false;
  $effect(() => {
    if (open && !wasOpen) {
      preview = null;
      playlistName = '';
      selectedIds = new Set();
      parsing = false;
      importing = false;
      dragging = false;
      error = null;
      songsStore.revalidate();
    }
    wasOpen = open;
  });

  const selectedSongIds = $derived(
    preview ? orderedSelectedSongIds(preview.matched, selectedIds) : []
  );
  const selectedCount = $derived(selectedSongIds.length);
  const canImport = $derived(
    !parsing && !importing && preview != null && playlistName.trim().length > 0 && selectedCount > 0
  );
  const importLabel = $derived(formatImportActionLabel(selectedCount));

  function openFilePicker(): void {
    if (parsing || importing) return;
    if (fileInput) {
      fileInput.value = '';
      fileInput.click();
    }
  }

  async function processFile(file: File): Promise<void> {
    const validationError = validatePlaylistImportFile(file);
    if (validationError) {
      error = validationError;
      return;
    }

    const handoff = captureFocusHandoff([sheetBodyEl, fileInput]);
    parsing = true;
    error = null;
    let succeeded = false;
    liveAnnouncer.announce('Analyzing playlist…', {
      politeness: 'polite',
      channel: 'playlist-import-status'
    });
    try {
      const result = await previewPlaylistImport(file);
      preview = result;
      playlistName = result.suggestedName;
      selectedIds = initialSelectedSongIds(result.matched);
      liveAnnouncer.announce(
        playlistImportPreviewAnnouncement(
          result.matched.length,
          result.matched.length + result.unmatched.length
        ),
        {
          politeness: 'polite',
          channel: 'playlist-import-status'
        }
      );
      succeeded = true;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Could not analyze the playlist file.';
    } finally {
      parsing = false;
    }
    void handoff.moveAfterTick(
      succeeded
        ? [() => nameInput, () => selectFileBtn]
        : [() => selectFileBtn, () => changeFileBtn, () => nameInput]
    );
  }

  function handleFileChange(event: Event): void {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    if (file) {
      void processFile(file);
    }
  }

  function handleDrop(event: DragEvent): void {
    event.preventDefault();
    dragging = false;
    if (parsing || importing) return;
    const file = event.dataTransfer?.files?.[0];
    if (file) {
      void processFile(file);
    }
  }

  function handleToggleTrack(songId: number): void {
    if (importing) return;
    selectedIds = toggleImportSelection(selectedIds, songId);
  }

  async function handleImport(): Promise<void> {
    if (!canImport) return;
    importing = true;
    error = null;
    try {
      const created = await playlistsStore.importPlaylist(playlistName.trim(), selectedSongIds);
      open = false;
      onimported?.(created);
    } catch (err) {
      error = err instanceof Error ? err.message : 'Could not import the playlist.';
    } finally {
      importing = false;
    }
  }
</script>

<input
  bind:this={fileInput}
  type="file"
  accept=".m3u,.m3u8,audio/x-mpegurl,application/vnd.apple.mpegurl"
  class="sr-only"
  tabindex={-1}
  aria-hidden="true"
  onchange={handleFileChange}
/>

<BottomSheet.Root
  bind:open
  title="Import M3U Playlist"
  class="md:max-w-[540px]"
  onOpenAutoFocus={(e) => {
    if (preview && nameInput) {
      e.preventDefault();
      nameInput.focus();
    }
  }}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (open = false)} disabled={importing}>
      Cancel
    </BottomSheet.Action>
  {/snippet}

  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={() => void handleImport()} disabled={!canImport}>
      {#if importing}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      {importLabel}
    </BottomSheet.Action>
  {/snippet}

  <div bind:this={sheetBodyEl} class="flex flex-col gap-4 pt-1 pb-2">
    {#if preview == null}
      <GroupedList.Section
        footer={error ??
          'Export a .m3u or .m3u8 playlist from Navidrome, Plex, or Jellyfin (max 5 MB, 2,000 tracks).'}
        footerId={error ? errorId : undefined}
        footerRole={error ? 'alert' : undefined}
      >
        <div
          role="region"
          aria-label="Playlist file upload"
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
              Analyzing playlist…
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
                Choose an M3U or M3U8 file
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
    {:else}
      <!-- 1. Playlist Name & Source File Grouped Card -->
      <GroupedList.Section
        footer={error ?? undefined}
        footerId={error ? errorId : undefined}
        footerRole={error ? 'alert' : undefined}
      >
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
        <GroupedList.Row>
          <div class="flex min-w-0 items-center justify-between gap-3 py-0.5">
            <span class="text-subheadline text-muted-foreground truncate md:text-sm">
              {preview.fileName} · {preview.totalEntries}
              {preview.totalEntries === 1 ? 'entry' : 'entries'}
              {#if preview.duplicateCount > 0}
                · {preview.duplicateCount}
                {preview.duplicateCount === 1 ? 'duplicate' : 'duplicates'} skipped
              {/if}
            </span>
            <button
              bind:this={changeFileBtn}
              type="button"
              onclick={openFilePicker}
              disabled={parsing || importing}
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

      <!-- 2. Matched in library -->
      <GroupedList.Section
        header={`Matched in library (${preview.matched.length})`}
        contentClass={preview.matched.length > 0 ? 'max-h-[260px] overflow-y-auto' : undefined}
      >
        {#if preview.matched.length === 0}
          <GroupedList.Row
            label="No tracks matched your library"
            sublabel="Check that the songs in this playlist are indexed and visible to your account."
          />
        {:else}
          <ul aria-label="Matched library tracks">
            {#each preview.matched as track, index (track.songId)}
              {@const isSelected = selectedIds.has(track.songId)}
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
                  onclick={() => handleToggleTrack(track.songId)}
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

      <!-- 3. Not in library -->
      {#if preview.unmatched.length > 0}
        <GroupedList.Section
          header={`Not in library (${preview.unmatched.length})`}
          footer="Unmatched tracks will be skipped."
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

<script lang="ts">
  import { untrack } from 'svelte';
  import { Dialog as DialogPrimitive } from 'bits-ui';
  import { ChevronDown, Loader2, Upload, X } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { holdAppInert } from '#lib/actions/inert-app.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { keepOpenForToasts } from '#lib/components/ui/sonner/keep-open.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    coverUrlForSong,
    getSongCoverUrl,
    updateAlbumMetadata,
    uploadAlbumCover,
    type AlbumSummary,
    type UpdateAlbumMetadataRequest
  } from '#lib/api-client.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    AlbumNumericTagError,
    buildUpdateAlbumMetadataPayload,
    createEmptyAlbumMixedFlags,
    createEmptyAlbumTagValues,
    formatAlbumSubtitle,
    hasUnsavedAlbumChanges,
    seedAlbumSnapshot,
    type AlbumMixedFlags,
    type AlbumNumericField,
    type AlbumStringField,
    type AlbumTagValues
  } from './edit-album-sheet-state.ts';

  const MAX_COVER_BYTES = 10 * 1024 * 1024;
  const ACCEPTED_MIME_TYPES = new Set([
    'image/jpeg',
    'image/png',
    'image/webp',
    'image/gif',
    'image/bmp'
  ]);

  type Props = {
    open?: boolean;
    album: AlbumSummary;
  };

  let { open = $bindable(false), album }: Props = $props();

  const uid = $props.id();

  let songIds = $state<number[]>([]);
  let coverSongId = $state<number | null>(null);
  let values = $state<AlbumTagValues>(createEmptyAlbumTagValues());
  let baseline = $state<AlbumTagValues>(createEmptyAlbumTagValues());
  let mixed = $state<AlbumMixedFlags>(createEmptyAlbumMixedFlags());
  let snapshotTitle = $state('');
  let snapshotArtist = $state('');
  let trackCount = $state(0);
  let hasDestination = $state(true);
  let extendedOpen = $state(false);

  type FormError = {
    field: AlbumNumericField | null;
    message: string;
  };

  let saving = $state(false);
  let uploadingCover = $state(false);
  let dragActive = $state(false);
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let fileInputEl = $state<HTMLInputElement | null>(null);
  let numericInputs = $state<Record<AlbumNumericField, HTMLInputElement | null>>({
    year: null,
    totalDiscs: null
  });
  let formEl = $state<HTMLFormElement | null>(null);
  let confirmDiscardOpen = $state(false);
  let discardingChanges = false;
  let lastFocusedFormEl: HTMLElement | null = null;
  let wasOpen = false;

  $effect(() => (open ? holdAppInert() : undefined));

  const hasUnsavedChanges = $derived(hasUnsavedAlbumChanges(values, baseline));
  const albumSubtitle = $derived(formatAlbumSubtitle(snapshotTitle, snapshotArtist, trackCount));

  const coverUrl = $derived.by(() => {
    if (uploadedCoverVersion != null && coverSongId != null) {
      return getSongCoverUrl(coverSongId, undefined, uploadedCoverVersion);
    }
    if (coverSongId != null) {
      const storeSong = songsStore.songsById.get(coverSongId);
      if (storeSong) return coverUrlForSong(storeSong);
      return getSongCoverUrl(coverSongId);
    }
    return album.coverUrl ?? null;
  });

  $effect(() => {
    if (!open) {
      wasOpen = false;
      confirmDiscardOpen = false;
      discardingChanges = false;
      return;
    }
    if (wasOpen) return;
    wasOpen = true;

    const snapshot = untrack(() => {
      const liveTracks = album.songs.map((s) => songsStore.songsById.get(s.id) ?? s);
      return seedAlbumSnapshot(liveTracks, album.title, album.artist);
    });

    songIds = snapshot.songIds;
    coverSongId = snapshot.coverSongId;
    values = snapshot.values;
    baseline = snapshot.baseline;
    mixed = snapshot.mixed;
    snapshotTitle = snapshot.snapshotTitle;
    snapshotArtist = snapshot.snapshotArtist;
    trackCount = snapshot.trackCount;
    hasDestination = snapshot.hasDestination;
    extendedOpen = false;
    coverError = null;
    formError = null;
    uploadedCoverVersion = null;
    dragActive = false;
    confirmDiscardOpen = false;
    discardingChanges = false;
    lastFocusedFormEl = null;
  });

  function clearNumericError(field: AlbumNumericField) {
    if (formError?.field === field) {
      formError = null;
    }
  }

  function requestClose() {
    if (saving) return;
    if (hasUnsavedChanges) {
      confirmDiscardOpen = true;
      return;
    }
    open = false;
  }

  function handleDialogOpenChange(nextOpen: boolean) {
    if (nextOpen) {
      open = true;
      return;
    }
    requestClose();
  }

  function handleInteractOutside(event: PointerEvent) {
    if (confirmDiscardOpen) {
      event.preventDefault();
      return;
    }
    keepOpenForToasts(event);
    if (!event.defaultPrevented && (saving || hasUnsavedChanges)) {
      event.preventDefault();
      requestClose();
    }
  }

  function handleEscapeKeydown(event: KeyboardEvent) {
    if (confirmDiscardOpen) {
      event.preventDefault();
      return;
    }
    if (saving || hasUnsavedChanges) {
      event.preventDefault();
      requestClose();
    }
  }

  function handleConfirmDiscard() {
    discardingChanges = true;
    confirmDiscardOpen = false;
    open = false;
  }

  function handleFormFocusIn(event: FocusEvent) {
    if (event.target instanceof HTMLElement) {
      lastFocusedFormEl = event.target;
    }
  }

  function handleDiscardAlertCloseAutoFocus(event: Event) {
    if (discardingChanges) return;
    event.preventDefault();
    const target =
      lastFocusedFormEl && formEl?.contains(lastFocusedFormEl)
        ? lastFocusedFormEl
        : (formEl?.querySelector<HTMLElement>('input:not(:disabled)') ?? null);
    target?.focus();
  }

  async function handleSave(event: SubmitEvent) {
    event.preventDefault();
    if (saving || uploadingCover || songIds.length === 0 || !hasUnsavedChanges) return;
    formError = null;

    let payload: UpdateAlbumMetadataRequest;
    try {
      payload = buildUpdateAlbumMetadataPayload(songIds, values, baseline);
    } catch (err) {
      const field = err instanceof AlbumNumericTagError ? err.field : null;
      formError = {
        field,
        message: err instanceof Error ? err.message : 'Check the highlighted fields.'
      };
      if (field) numericInputs[field]?.focus();
      return;
    }

    saving = true;
    try {
      const res = await updateAlbumMetadata(payload);
      for (const updated of res.songs) {
        songsStore.applySongPatch(updated.id, {
          title: updated.title,
          artist: updated.artist,
          albumArtist: updated.albumArtist,
          album: updated.album,
          year: updated.year ?? null,
          trackNumber: updated.trackNumber ?? null,
          discNumber: updated.discNumber ?? null,
          totalDiscs: updated.totalDiscs ?? null,
          genre: updated.genre,
          label: updated.label,
          releaseDate: updated.releaseDate,
          libraryBuildStatus: updated.libraryBuildStatus,
          hasCoverArt: updated.hasCoverArt,
          coverVersion: updated.coverVersion
        });
      }
      void songsStore.loadSongs({ silent: true });
      toast.success('Album tags saved', {
        description: `Updated ${res.updatedCount} ${res.updatedCount === 1 ? 'track' : 'tracks'} and locked manual approval.`
      });
      open = false;
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not save album tags.';
      formError = { field: null, message: msg };
      toast.error('Could not save album tags', { description: msg });
    } finally {
      saving = false;
    }
  }

  async function handleCoverFile(file: File | null | undefined) {
    if (!file || uploadingCover || songIds.length === 0) return;
    coverError = null;

    if (file.size > MAX_COVER_BYTES) {
      coverError = 'Cover image must be 10 MB or smaller.';
      return;
    }
    if (file.type && !ACCEPTED_MIME_TYPES.has(file.type.toLowerCase())) {
      coverError = 'Upload a JPG, PNG, WebP, GIF, or BMP image.';
      return;
    }

    uploadingCover = true;
    try {
      const res = await uploadAlbumCover(songIds, file);
      const previewMatch =
        (coverSongId != null ? res.songs.find((s) => s.id === coverSongId) : null) ?? res.songs[0];
      uploadedCoverVersion = previewMatch?.coverVersion ?? String(Date.now());
      for (const updated of res.songs) {
        songsStore.applySongPatch(updated.id, {
          hasCoverArt: updated.hasCoverArt,
          coverVersion: updated.coverVersion
        });
      }
      void songsStore.loadSongs({ silent: true });
      toast.success('Album cover updated');
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not upload cover image.';
      coverError = msg;
      toast.error('Could not update album cover', { description: msg });
    } finally {
      uploadingCover = false;
      if (fileInputEl) fileInputEl.value = '';
    }
  }

  function onFileInputChange(event: Event) {
    const input = event.currentTarget as HTMLInputElement;
    void handleCoverFile(input.files?.[0]);
  }

  function onDrop(event: DragEvent) {
    event.preventDefault();
    dragActive = false;
    if (!hasDestination || uploadingCover) return;
    void handleCoverFile(event.dataTransfer?.files?.[0]);
  }

  function onDragOver(event: DragEvent) {
    event.preventDefault();
    if (hasDestination && !uploadingCover) dragActive = true;
  }

  function onDragLeave() {
    dragActive = false;
  }
</script>

{#snippet textField(
  field: AlbumStringField,
  idSuffix: string,
  label: string,
  mixedLabel = 'Mixed values',
  placeholder?: string
)}
  <div>
    <div class="mb-1 flex items-center justify-between gap-2">
      <Label for="{uid}-{idSuffix}" class="text-muted-foreground text-xs font-medium">
        {label}
      </Label>
      {#if mixed[field] && values[field] === ''}
        <span class="text-muted-foreground-dim text-nav-xs">{mixedLabel}</span>
      {/if}
    </div>
    <Input
      id="{uid}-{idSuffix}"
      type="text"
      placeholder={mixed[field] ? 'Multiple values' : placeholder}
      bind:value={values[field]}
      busy={saving}
      class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
    />
  </div>
{/snippet}

{#snippet numericField(field: AlbumNumericField, idSuffix: string, label: string)}
  <div>
    <div class="mb-1 flex items-center justify-between gap-2">
      <Label for="{uid}-{idSuffix}" class="text-muted-foreground text-xs font-medium">
        {label}
      </Label>
      {#if mixed[field] && values[field] === ''}
        <span class="text-muted-foreground-dim text-nav-xs">Mixed</span>
      {/if}
    </div>
    <Input
      bind:ref={numericInputs[field]}
      id="{uid}-{idSuffix}"
      type="text"
      inputmode="numeric"
      placeholder={mixed[field] ? 'Multiple values' : 'None'}
      bind:value={values[field]}
      oninput={() => clearNumericError(field)}
      busy={saving}
      aria-invalid={formError?.field === field || undefined}
      aria-describedby={formError?.field === field ? `${uid}-form-error` : undefined}
      class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
    />
  </div>
{/snippet}

<DialogPrimitive.Root {open} onOpenChange={handleDialogOpenChange}>
  <DialogPrimitive.Portal>
    <DialogPrimitive.Overlay
      class="data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-0 z-50 bg-black/25 backdrop-blur-[1px] duration-150"
    />
    <DialogPrimitive.Content
      data-slot="edit-album-drawer"
      data-elevated=""
      onInteractOutside={handleInteractOutside}
      onEscapeKeydown={handleEscapeKeydown}
      class="bg-popover text-popover-foreground border-separator data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-x-0 bottom-0 z-50 flex max-h-[92svh] w-full flex-col rounded-t-2xl border-t shadow-[0_8px_24px_rgb(0_0_0/0.14)] duration-150 focus-visible:outline-hidden md:inset-y-0 md:right-0 md:left-auto md:max-h-none md:w-[440px] md:rounded-none md:border-t-0 md:border-l"
    >
      <div
        class="border-separator flex shrink-0 items-start justify-between gap-3 border-b px-6 py-4"
      >
        <div class="min-w-0">
          <DialogPrimitive.Title class="text-headline text-foreground font-semibold">
            Edit album
          </DialogPrimitive.Title>
          {#if albumSubtitle}
            <p
              class="text-muted-foreground mt-0.5 truncate text-xs"
              data-slot="edit-album-subtitle"
            >
              {albumSubtitle}
            </p>
          {/if}
        </div>
        <Button
          type="button"
          variant="ghost"
          size="icon"
          aria-label="Close drawer"
          disabled={saving}
          onclick={requestClose}
          class="text-muted-foreground hover:text-foreground -mr-1.5 size-8 shrink-0 rounded-lg"
        >
          <X class="size-4" />
        </Button>
      </div>

      <form
        bind:this={formEl}
        id="{uid}-form"
        onsubmit={handleSave}
        onfocusin={handleFormFocusIn}
        class="flex min-h-0 flex-1 flex-col"
      >
        <div class="min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
          <!-- Cover art preview + upload dropzone -->
          <div class="flex items-start gap-4">
            <Cover
              artist={values.albumArtist || values.artist || snapshotArtist || 'Unknown'}
              title={values.album || snapshotTitle || 'Album'}
              {coverUrl}
              size={76}
              corner={8}
              dprCap={2}
              class="border-separator shrink-0 border"
            />
            <div class="min-w-0 flex-1 space-y-2">
              <input
                bind:this={fileInputEl}
                type="file"
                accept="image/jpeg,image/png,image/webp,image/gif,image/bmp"
                class="sr-only"
                tabindex={-1}
                aria-hidden="true"
                onchange={onFileInputChange}
                disabled={uploadingCover || !hasDestination}
              />
              <Button
                type="button"
                variant="secondary"
                size="sm"
                busy={uploadingCover}
                disabled={!hasDestination}
                onclick={() => fileInputEl?.click()}
                class="h-8 gap-1.5 rounded-lg px-3 text-xs font-medium"
              >
                {#if uploadingCover}
                  <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
                  Uploading…
                {:else}
                  <Upload class="size-3.5" aria-hidden="true" />
                  Replace cover
                {/if}
              </Button>
              <div
                role="region"
                aria-label="Cover image dropzone"
                ondragover={onDragOver}
                ondragleave={onDragLeave}
                ondrop={onDrop}
                class={cn(
                  'rounded-lg border border-dashed px-3 py-2 text-center transition-colors',
                  dragActive ? 'border-primary bg-primary/8' : 'border-control-border bg-muted'
                )}
              >
                <p class="text-muted-foreground text-nav-xs leading-snug">
                  {#if !hasDestination}
                    Available after this album is built into the library
                  {:else}
                    Drop JPG, PNG, or WebP · max 10 MB
                  {/if}
                </p>
              </div>
              {#if coverError}
                <p class="text-destructive-text text-xs" role="alert">{coverError}</p>
              {/if}
            </div>
          </div>

          <!-- Shared album tag inputs (per-track fields like Title, Track #, Disc # are excluded) -->
          <div class="space-y-3.5">
            {@render textField('album', 'album', 'Album')}
            {@render textField('albumArtist', 'album-artist', 'Album artist')}
            {@render textField('artist', 'artist', 'Artist')}

            <div class="grid grid-cols-2 gap-3">
              {@render numericField('year', 'year', 'Year')}
              {@render numericField('totalDiscs', 'total-discs', 'Total discs')}
            </div>

            {@render textField('genre', 'genre', 'Genre')}
          </div>

          <!-- Collapsible Extended tags section -->
          <div class="border-separator border-t pt-4">
            <button
              type="button"
              aria-expanded={extendedOpen}
              aria-controls={extendedOpen ? `${uid}-extended-tags` : undefined}
              onclick={() => (extendedOpen = !extendedOpen)}
              class="group flex min-h-8 w-full items-center justify-between py-1 text-left"
            >
              <span class="text-foreground text-sm font-semibold">Extended tags</span>
              <ChevronDown
                class={cn(
                  'text-muted-foreground group-hover:text-foreground size-4 transition-transform duration-150',
                  extendedOpen ? 'rotate-0' : '-rotate-90'
                )}
                aria-hidden="true"
              />
            </button>

            {#if extendedOpen}
              <div id="{uid}-extended-tags" class="mt-3 space-y-3.5">
                <div class="grid grid-cols-2 gap-3">
                  {@render textField('label', 'label', 'Label', 'Mixed')}
                  {@render textField('catalogNumber', 'catalog-number', 'Catalog #', 'Mixed')}
                </div>

                {@render textField(
                  'releaseDate',
                  'release-date',
                  'Release date',
                  'Mixed values',
                  'YYYY-MM-DD'
                )}

                {@render textField(
                  'albumArtistSort',
                  'album-artist-sort',
                  'Album artist sort',
                  'Mixed values'
                )}

                <div class="flex items-center justify-between gap-3 pt-1">
                  <div class="flex items-center gap-2">
                    <Label
                      for="{uid}-compilation"
                      class="text-foreground cursor-pointer text-sm font-normal"
                    >
                      Compilation
                    </Label>
                    {#if mixed.isCompilation && values.isCompilation == null}
                      <span class="text-muted-foreground-dim text-nav-xs">Mixed</span>
                    {/if}
                  </div>
                  <Switch
                    id="{uid}-compilation"
                    checked={values.isCompilation === true}
                    onCheckedChange={(checked) => {
                      values.isCompilation = checked;
                    }}
                    disabled={saving}
                  />
                </div>
              </div>
            {/if}
          </div>

          {#if formError}
            <p id="{uid}-form-error" class="text-destructive-text text-xs" role="alert">
              {formError.message}
            </p>
          {/if}

          <p class="text-muted-foreground pt-1 text-xs">
            Only modified fields are updated across all {trackCount}
            {trackCount === 1 ? 'track' : 'tracks'}. Saving locks manual approval and queues
            re-tagging.
          </p>
        </div>

        <div
          class="border-separator bg-popover flex shrink-0 items-center justify-end gap-3 border-t px-6 py-4"
        >
          <Button
            type="button"
            variant="secondary"
            onclick={requestClose}
            disabled={saving}
            class="rounded-lg px-4"
          >
            Cancel
          </Button>
          <Button
            type="submit"
            busy={saving}
            disabled={uploadingCover || !hasUnsavedChanges}
            class="gap-1.5 rounded-full px-5"
          >
            {#if saving}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            Save changes
          </Button>
        </div>
      </form>
    </DialogPrimitive.Content>
  </DialogPrimitive.Portal>
</DialogPrimitive.Root>

<AlertDialog.Root bind:open={confirmDiscardOpen}>
  <AlertDialog.Content onCloseAutoFocus={handleDiscardAlertCloseAutoFocus}>
    <AlertDialog.Header>
      <AlertDialog.Title>Discard unsaved changes?</AlertDialog.Title>
      <AlertDialog.Description>
        {#if snapshotTitle}
          You have unsaved album tag edits for {snapshotTitle}. Closing now will lose those changes.
        {:else}
          You have unsaved album tag edits. Closing now will lose those changes.
        {/if}
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Keep editing</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={handleConfirmDiscard}>
        Discard changes
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

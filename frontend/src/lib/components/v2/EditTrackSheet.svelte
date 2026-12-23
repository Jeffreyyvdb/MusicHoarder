<script lang="ts" module>
  export type { TrackEditInitial } from './edit-track-sheet-state.ts';
</script>

<script lang="ts">
  import { untrack } from 'svelte';
  import { Dialog as DialogPrimitive } from 'bits-ui';
  import { Loader2, Upload, X } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { holdAppInert } from '#lib/actions/inert-app.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { keepOpenForToasts } from '#lib/components/ui/sonner/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    coverUrlForSong,
    fetchEnrichmentDetail,
    getSongCoverUrl,
    updateSongMetadata,
    uploadSongCover,
    type UpdateSongMetadataRequest,
    type UpdateSongMetadataResponse,
    type UploadSongCoverResponse
  } from '#lib/api-client.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    buildUpdateMetadataPayload,
    createEmptyTagValues,
    formatTrackSubtitle,
    hasUnsavedTagChanges,
    mergeHydratedDetail,
    NumericFieldValidationError,
    seedTrackSnapshot,
    type NumericTagFlags,
    type TagField,
    type TagValues,
    type TrackEditInitial
  } from './edit-track-sheet-state.ts';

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
    songId: number;
    initial?: TrackEditInitial;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
    onsaved?: (result: {
      metadata?: UpdateSongMetadataResponse;
      cover?: UploadSongCoverResponse;
    }) => void;
  };

  let { open = $bindable(false), songId, initial, nested = false, onsaved }: Props = $props();

  const uid = $props.id();

  let activeSongId = $state<number | null>(null);
  const effectiveSongId = $derived(activeSongId ?? songId);
  const activeStoreSong = $derived(songsStore.songsById.get(effectiveSongId) ?? null);

  let values = $state<TagValues>(createEmptyTagValues());
  let baseline = $state<TagValues>(createEmptyTagValues());
  let hadNumericValue = $state<NumericTagFlags>({
    year: false,
    trackNumber: false,
    discNumber: false
  });
  let dirtyFields = new Set<TagField>();

  let snapshotTitle = $state('');
  let snapshotArtist = $state('');
  let snapshotFileName = $state('');
  let hasDestination = $state(true);

  type NumericField = 'year' | 'trackNumber' | 'discNumber';
  type FormError = {
    field: NumericField | null;
    message: string;
  };

  let saving = $state(false);
  let uploadingCover = $state(false);
  let dragActive = $state(false);
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let fileInputEl = $state<HTMLInputElement | null>(null);
  let formEl = $state<HTMLFormElement | null>(null);
  let yearInputEl = $state<HTMLInputElement | null>(null);
  let trackNumberInputEl = $state<HTMLInputElement | null>(null);
  let discNumberInputEl = $state<HTMLInputElement | null>(null);
  let confirmDiscardOpen = $state(false);
  let discardingChanges = false;
  let lastFocusedFormEl: HTMLElement | null = null;
  let wasOpen = false;
  let hydrateSeq = 0;

  $effect(() => (open ? holdAppInert() : undefined));

  const hasUnsavedChanges = $derived(hasUnsavedTagChanges(values, baseline));
  const trackSubtitle = $derived(
    formatTrackSubtitle(snapshotTitle, snapshotArtist, snapshotFileName)
  );
  const discardTrackName = $derived(snapshotTitle.trim() || snapshotFileName.trim());

  const coverUrl = $derived.by(() => {
    if (uploadedCoverVersion != null) {
      return getSongCoverUrl(effectiveSongId, undefined, uploadedCoverVersion);
    }
    if (activeStoreSong != null) {
      return coverUrlForSong(activeStoreSong);
    }
    return getSongCoverUrl(effectiveSongId);
  });

  function markDirty(field: TagField) {
    dirtyFields.add(field);
  }

  $effect(() => {
    if (!open) {
      wasOpen = false;
      hydrateSeq += 1;
      confirmDiscardOpen = false;
      discardingChanges = false;
      return;
    }
    if (wasOpen) return;
    wasOpen = true;

    const snapshot = untrack(() => {
      const id = songId;
      const store = songsStore.songsById.get(id) ?? null;
      return seedTrackSnapshot(id, store, initial);
    });

    activeSongId = snapshot.songId;
    values = snapshot.values;
    baseline = snapshot.baseline;
    hadNumericValue = snapshot.hadNumericValue;
    dirtyFields = new Set();
    snapshotTitle = snapshot.snapshotTitle;
    snapshotArtist = snapshot.snapshotArtist;
    snapshotFileName = snapshot.snapshotFileName;
    hasDestination = snapshot.hasDestination;
    coverError = null;
    formError = null;
    uploadedCoverVersion = null;
    dragActive = false;
    confirmDiscardOpen = false;
    discardingChanges = false;
    lastFocusedFormEl = null;

    const seq = ++hydrateSeq;
    void fetchEnrichmentDetail(snapshot.songId)
      .then((detail) => {
        if (seq !== hydrateSeq || !open) return;
        const merged = mergeHydratedDetail(
          values,
          baseline,
          dirtyFields,
          hadNumericValue,
          detail,
          snapshotTitle,
          snapshotArtist
        );
        values = merged.values;
        baseline = merged.baseline;
        hadNumericValue = merged.hadNumericValue;
        snapshotTitle = merged.snapshotTitle;
        snapshotArtist = merged.snapshotArtist;
        hasDestination = Boolean(detail.destinationPath ?? activeStoreSong?.destinationPath);
      })
      .catch(() => {
        // Store / initial values remain editable even if detail fetch fails.
      });
  });

  function focusNumericField(field: NumericField) {
    const inputByField: Record<NumericField, HTMLInputElement | null> = {
      year: yearInputEl,
      trackNumber: trackNumberInputEl,
      discNumber: discNumberInputEl
    };
    inputByField[field]?.focus();
  }

  function clearFieldError(field: NumericField) {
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
    if (saving || uploadingCover) return;
    formError = null;

    let payload: UpdateSongMetadataRequest;
    try {
      payload = buildUpdateMetadataPayload(values, hadNumericValue);
    } catch (err) {
      if (err instanceof NumericFieldValidationError) {
        formError = { field: err.field, message: err.message };
        focusNumericField(err.field);
        return;
      }
      formError = {
        field: null,
        message: err instanceof Error ? err.message : 'Check the highlighted fields.'
      };
      return;
    }

    const targetSongId = effectiveSongId;
    saving = true;
    try {
      const updated = await updateSongMetadata(targetSongId, payload);
      songsStore.applySongPatch(targetSongId, {
        title: updated.title,
        artist: updated.artist,
        albumArtist: updated.albumArtist,
        album: updated.album,
        year: updated.year ?? null,
        trackNumber: updated.trackNumber ?? null,
        discNumber: updated.discNumber ?? null,
        genre: updated.genre,
        libraryBuildStatus: updated.libraryBuildStatus,
        hasCoverArt: updated.hasCoverArt,
        coverVersion: updated.coverVersion
      });
      void songsStore.loadSongs({ silent: true });
      onsaved?.({ metadata: updated });
      toast.success('Track tags saved', {
        description: 'Manual approval locked and library re-tagging queued.'
      });
      open = false;
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not save track tags.';
      formError = { field: null, message: msg };
      toast.error('Could not save track tags', { description: msg });
    } finally {
      saving = false;
    }
  }

  async function handleCoverFile(file: File | null | undefined) {
    if (!file || uploadingCover) return;
    coverError = null;

    if (file.size > MAX_COVER_BYTES) {
      coverError = 'Cover image must be 10 MB or smaller.';
      return;
    }
    if (file.type && !ACCEPTED_MIME_TYPES.has(file.type.toLowerCase())) {
      coverError = 'Upload a JPG, PNG, WebP, GIF, or BMP image.';
      return;
    }

    const targetSongId = effectiveSongId;
    uploadingCover = true;
    try {
      const res = await uploadSongCover(targetSongId, file);
      uploadedCoverVersion = res.coverVersion ?? String(Date.now());
      songsStore.applySongPatch(targetSongId, {
        hasCoverArt: res.hasCoverArt,
        coverVersion: res.coverVersion
      });
      void songsStore.loadSongs({ silent: true });
      onsaved?.({ cover: res });
      toast.success('Cover artwork updated');
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not upload cover image.';
      coverError = msg;
      toast.error('Could not update cover', { description: msg });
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

<DialogPrimitive.Root {open} onOpenChange={handleDialogOpenChange}>
  <DialogPrimitive.Portal>
    <DialogPrimitive.Overlay
      class={cn(
        'data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-0 bg-black/25 backdrop-blur-[1px] duration-150',
        nested ? 'z-[70]' : 'z-50'
      )}
    />
    <DialogPrimitive.Content
      data-slot="edit-track-drawer"
      data-elevated=""
      onInteractOutside={handleInteractOutside}
      onEscapeKeydown={handleEscapeKeydown}
      class={cn(
        'bg-popover text-popover-foreground border-separator data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-x-0 bottom-0 flex max-h-[92svh] w-full flex-col rounded-t-2xl border-t shadow-[0_8px_24px_rgb(0_0_0/0.14)] duration-150 focus-visible:outline-hidden md:inset-y-0 md:right-0 md:left-auto md:max-h-none md:w-[420px] md:rounded-none md:border-t-0 md:border-l',
        nested ? 'z-[70]' : 'z-50',
        nested ? mediaAppearance() : undefined
      )}
    >
      <div
        class="border-separator flex shrink-0 items-start justify-between gap-3 border-b px-6 py-4"
      >
        <div class="min-w-0">
          <DialogPrimitive.Title class="text-headline text-foreground font-semibold">
            Edit track
          </DialogPrimitive.Title>
          {#if trackSubtitle}
            <p
              class="text-muted-foreground mt-0.5 truncate text-xs"
              data-slot="edit-track-subtitle"
            >
              {trackSubtitle}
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
              artist={values.artist || 'Unknown'}
              title={values.album || values.title || 'Track'}
              {coverUrl}
              size={80}
              corner={8}
              dprCap={2}
              class="border-separator shrink-0 border"
            />
            <div class="min-w-0 flex-1 space-y-2.5">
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
                disabled={uploadingCover || !hasDestination}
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
                  'rounded-lg border border-dashed px-3 py-2.5 text-center transition-colors',
                  dragActive ? 'border-primary bg-primary/8' : 'border-separator bg-muted'
                )}
              >
                <p class="text-muted-foreground text-nav-xs leading-snug">
                  {#if !hasDestination}
                    Available after this track is built into the library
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

          <!-- Grouped tag inputs -->
          <div class="space-y-3.5">
            <div>
              <Label for="{uid}-title" class="text-muted-foreground mb-1 block text-xs font-medium">
                Title
              </Label>
              <Input
                id="{uid}-title"
                type="text"
                bind:value={values.title}
                oninput={() => markDirty('title')}
                disabled={saving}
                class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
              />
            </div>

            <div>
              <Label
                for="{uid}-artist"
                class="text-muted-foreground mb-1 block text-xs font-medium"
              >
                Artist
              </Label>
              <Input
                id="{uid}-artist"
                type="text"
                bind:value={values.artist}
                oninput={() => markDirty('artist')}
                disabled={saving}
                class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
              />
            </div>

            <div>
              <Label
                for="{uid}-album-artist"
                class="text-muted-foreground mb-1 block text-xs font-medium"
              >
                Album artist
              </Label>
              <Input
                id="{uid}-album-artist"
                type="text"
                bind:value={values.albumArtist}
                oninput={() => markDirty('albumArtist')}
                disabled={saving}
                class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
              />
            </div>

            <div>
              <Label for="{uid}-album" class="text-muted-foreground mb-1 block text-xs font-medium">
                Album
              </Label>
              <Input
                id="{uid}-album"
                type="text"
                bind:value={values.album}
                oninput={() => markDirty('album')}
                disabled={saving}
                class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
              />
            </div>

            <div class="grid grid-cols-2 gap-3">
              <div>
                <Label
                  for="{uid}-year"
                  class="text-muted-foreground mb-1 block text-xs font-medium"
                >
                  Year
                </Label>
                <Input
                  bind:ref={yearInputEl}
                  id="{uid}-year"
                  type="text"
                  inputmode="numeric"
                  placeholder="None"
                  bind:value={values.year}
                  oninput={() => {
                    markDirty('year');
                    clearFieldError('year');
                  }}
                  disabled={saving}
                  aria-invalid={formError?.field === 'year' || undefined}
                  aria-describedby={formError?.field === 'year' ? `${uid}-form-error` : undefined}
                  class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
                />
              </div>
              <div>
                <Label
                  for="{uid}-track-number"
                  class="text-muted-foreground mb-1 block text-xs font-medium"
                >
                  Track #
                </Label>
                <Input
                  bind:ref={trackNumberInputEl}
                  id="{uid}-track-number"
                  type="text"
                  inputmode="numeric"
                  placeholder="None"
                  bind:value={values.trackNumber}
                  oninput={() => {
                    markDirty('trackNumber');
                    clearFieldError('trackNumber');
                  }}
                  disabled={saving}
                  aria-invalid={formError?.field === 'trackNumber' || undefined}
                  aria-describedby={formError?.field === 'trackNumber'
                    ? `${uid}-form-error`
                    : undefined}
                  class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
                />
              </div>
            </div>

            <div class="grid grid-cols-2 gap-3">
              <div>
                <Label
                  for="{uid}-disc-number"
                  class="text-muted-foreground mb-1 block text-xs font-medium"
                >
                  Disc #
                </Label>
                <Input
                  bind:ref={discNumberInputEl}
                  id="{uid}-disc-number"
                  type="text"
                  inputmode="numeric"
                  placeholder="None"
                  bind:value={values.discNumber}
                  oninput={() => {
                    markDirty('discNumber');
                    clearFieldError('discNumber');
                  }}
                  disabled={saving}
                  aria-invalid={formError?.field === 'discNumber' || undefined}
                  aria-describedby={formError?.field === 'discNumber'
                    ? `${uid}-form-error`
                    : undefined}
                  class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
                />
              </div>
              <div>
                <Label
                  for="{uid}-genre"
                  class="text-muted-foreground mb-1 block text-xs font-medium"
                >
                  Genre
                </Label>
                <Input
                  id="{uid}-genre"
                  type="text"
                  bind:value={values.genre}
                  oninput={() => markDirty('genre')}
                  disabled={saving}
                  class="bg-secondary focus-visible:bg-background h-9 rounded-lg border-transparent"
                />
              </div>
            </div>
          </div>

          {#if formError}
            <p id="{uid}-form-error" class="text-destructive-text text-xs" role="alert">
              {formError.message}
            </p>
          {/if}

          <p class="text-muted-foreground pt-1 text-xs">
            Saving locks manual approval and re-tags the library file.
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
            disabled={saving || uploadingCover}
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
  <AlertDialog.Content
    class={cn(nested ? mediaAppearance() : undefined)}
    onCloseAutoFocus={handleDiscardAlertCloseAutoFocus}
  >
    <AlertDialog.Header>
      <AlertDialog.Title>Discard unsaved changes?</AlertDialog.Title>
      <AlertDialog.Description>
        {#if discardTrackName}
          You have unsaved tag edits for {discardTrackName}. Closing now will lose those changes.
        {:else}
          You have unsaved tag edits. Closing now will lose those changes.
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

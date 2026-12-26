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
  import {
    SegmentedControl,
    tabpanelProps,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import { keepOpenForToasts } from '#lib/components/ui/sonner/keep-open.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    coverUrlForSong,
    fetchEnrichmentDetail,
    fetchTrackLyrics,
    getSongCoverUrl,
    updateSongLyrics,
    updateSongMetadata,
    uploadSongCover,
    type UpdateSongLyricsResponse,
    type UpdateSongMetadataRequest,
    type UpdateSongMetadataResponse,
    type UploadSongCoverResponse
  } from '#lib/api-client.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import {
    NumericTagError,
    buildUpdateLyricsPayload,
    buildUpdateMetadataPayload,
    createEmptyLyricsValues,
    createEmptyTagValues,
    defaultLyricsMode,
    formatTrackSubtitle,
    hasAnyUnsavedTrackChanges,
    hasUnsavedLyricsChanges,
    hasUnsavedTagChanges,
    mergeHydratedDetail,
    mergeHydratedLyrics,
    seedTrackSnapshot,
    type LyricsEditValues,
    type LyricsField,
    type LyricsMode,
    type NumericTagField,
    type NumericTagFlags,
    type StringTagField,
    type TagField,
    type TagValues,
    type TrackEditInitial
  } from './edit-track-sheet-state.ts';

  const MAX_COVER_BYTES = 10 * 1024 * 1024;
  const MAX_LYRICS_CHARACTERS = 131_072;
  const ACCEPTED_MIME_TYPES = new Set([
    'image/jpeg',
    'image/png',
    'image/webp',
    'image/gif',
    'image/bmp'
  ]);

  type SheetTab = 'tags' | 'lyrics';

  const SHEET_TABS: readonly SegmentedControlItem<SheetTab>[] = [
    { value: 'tags', label: 'Tags' },
    { value: 'lyrics', label: 'Lyrics' }
  ];

  const LYRICS_MODES: readonly SegmentedControlItem<LyricsMode>[] = [
    { value: 'synced', label: 'Synced (.lrc)' },
    { value: 'plain', label: 'Plain text' }
  ];

  type Props = {
    open?: boolean;
    songId: number;
    initial?: TrackEditInitial;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
    onsaved?: (result: {
      metadata?: UpdateSongMetadataResponse;
      cover?: UploadSongCoverResponse;
      lyrics?: UpdateSongLyricsResponse;
    }) => void;
  };

  let { open = $bindable(false), songId, initial, nested = false, onsaved }: Props = $props();

  const uid = $props.id();

  let activeSongId = $state<number | null>(null);
  const effectiveSongId = $derived(activeSongId ?? songId);
  const activeStoreSong = $derived(songsStore.songsById.get(effectiveSongId) ?? null);

  let activeTab = $state<SheetTab>('tags');
  let extendedOpen = $state(false);

  let values = $state<TagValues>(createEmptyTagValues());
  let baseline = $state<TagValues>(createEmptyTagValues());
  let hadNumericValue = $state<NumericTagFlags>({
    year: false,
    trackNumber: false,
    discNumber: false,
    totalDiscs: false
  });
  let dirtyFields = new Set<TagField>();

  let lyricsValues = $state<LyricsEditValues>(createEmptyLyricsValues());
  let lyricsBaseline = $state<LyricsEditValues>(createEmptyLyricsValues());
  let lyricsMode = $state<LyricsMode>('synced');
  let lyricsDirtyFields = new Set<LyricsField>();
  let lyricsModeTouched = false;
  let loadingLyrics = $state(false);
  let savingLyrics = $state(false);
  let lyricsError = $state<string | null>(null);

  let snapshotTitle = $state('');
  let snapshotArtist = $state('');
  let snapshotFileName = $state('');
  let hasDestination = $state(true);

  type FormError = {
    field: NumericTagField | null;
    message: string;
  };

  let saving = $state(false);
  let uploadingCover = $state(false);
  let dragActive = $state(false);
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let fileInputEl = $state<HTMLInputElement | null>(null);
  let numericInputs = $state<Record<NumericTagField, HTMLInputElement | null>>({
    year: null,
    trackNumber: null,
    discNumber: null,
    totalDiscs: null
  });
  let formEl = $state<HTMLFormElement | null>(null);
  let confirmDiscardOpen = $state(false);
  let discardingChanges = false;
  let lastFocusedFormEl: HTMLElement | null = null;
  let wasOpen = false;
  let hydrateSeq = 0;

  $effect(() => (open ? holdAppInert() : undefined));

  const tagsDirty = $derived(hasUnsavedTagChanges(values, baseline));
  const lyricsDirty = $derived(hasUnsavedLyricsChanges(lyricsValues, lyricsBaseline));
  const hasUnsavedChanges = $derived(
    hasAnyUnsavedTrackChanges(values, baseline, lyricsValues, lyricsBaseline)
  );
  const busy = $derived(saving || savingLyrics);
  const activeLyricsText = $derived(
    lyricsMode === 'synced' ? lyricsValues.syncedLyrics : lyricsValues.plainLyrics
  );
  const lyricsOverLimit = $derived(
    !lyricsValues.isInstrumental &&
      (lyricsValues.syncedLyrics.length > MAX_LYRICS_CHARACTERS ||
        lyricsValues.plainLyrics.length > MAX_LYRICS_CHARACTERS)
  );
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

  function markLyricsDirty(field: LyricsField) {
    lyricsDirtyFields.add(field);
    lyricsError = null;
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
    activeTab = 'tags';
    extendedOpen = false;
    values = snapshot.values;
    baseline = snapshot.baseline;
    hadNumericValue = snapshot.hadNumericValue;
    dirtyFields = new Set();
    lyricsValues = createEmptyLyricsValues();
    lyricsBaseline = createEmptyLyricsValues();
    lyricsDirtyFields = new Set();
    lyricsMode = 'synced';
    lyricsModeTouched = false;
    loadingLyrics = true;
    lyricsError = null;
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

    void fetchTrackLyrics(snapshot.songId)
      .then((lyrics) => {
        if (seq !== hydrateSeq || !open) return;
        const merged = mergeHydratedLyrics(lyricsValues, lyricsBaseline, lyricsDirtyFields, lyrics);
        lyricsValues = merged.values;
        lyricsBaseline = merged.baseline;
        if (!lyricsModeTouched) {
          lyricsMode = defaultLyricsMode(merged.values);
        }
      })
      .catch(() => {
        // Empty editor remains usable even if lyrics fetch fails.
      })
      .finally(() => {
        if (seq === hydrateSeq) loadingLyrics = false;
      });
  });

  function clearFieldError(field: NumericTagField) {
    if (formError?.field === field) {
      formError = null;
    }
  }

  function requestClose() {
    if (busy) return;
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
    if (!event.defaultPrevented && (busy || hasUnsavedChanges)) {
      event.preventDefault();
      requestClose();
    }
  }

  function handleEscapeKeydown(event: KeyboardEvent) {
    if (confirmDiscardOpen) {
      event.preventDefault();
      return;
    }
    if (busy || hasUnsavedChanges) {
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
        : (formEl?.querySelector<HTMLElement>('input:not(:disabled), textarea:not(:disabled)') ??
          null);
    target?.focus();
  }

  async function handleSaveTags(event: SubmitEvent) {
    event.preventDefault();
    if (saving || uploadingCover) return;
    formError = null;

    let payload: UpdateSongMetadataRequest;
    try {
      payload = buildUpdateMetadataPayload(values, hadNumericValue, baseline);
    } catch (err) {
      const field = err instanceof NumericTagError ? err.field : null;
      formError = {
        field,
        message: err instanceof Error ? err.message : 'Check the highlighted fields.'
      };
      if (field) numericInputs[field]?.focus();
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
        totalDiscs: updated.totalDiscs ?? null,
        genre: updated.genre,
        label: updated.label,
        releaseDate: updated.releaseDate,
        libraryBuildStatus: updated.libraryBuildStatus,
        hasCoverArt: updated.hasCoverArt,
        coverVersion: updated.coverVersion
      });
      void songsStore.loadSongs({ silent: true });
      baseline = { ...values };
      hadNumericValue = {
        year: values.year.trim() !== '',
        trackNumber: values.trackNumber.trim() !== '',
        discNumber: values.discNumber.trim() !== '',
        totalDiscs: values.totalDiscs.trim() !== ''
      };
      dirtyFields = new Set();
      onsaved?.({ metadata: updated });
      toast.success('Track tags saved', {
        description: 'Manual approval locked and library re-tagging queued.'
      });
      if (!lyricsDirty) {
        open = false;
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not save track tags.';
      formError = { field: null, message: msg };
      toast.error('Could not save track tags', { description: msg });
    } finally {
      saving = false;
    }
  }

  async function handleSaveLyrics(event: SubmitEvent) {
    event.preventDefault();
    if (savingLyrics) return;
    lyricsError = null;

    if (lyricsOverLimit) {
      lyricsError = `Lyrics must be ${MAX_LYRICS_CHARACTERS.toLocaleString()} characters or fewer.`;
      return;
    }

    const payload = buildUpdateLyricsPayload(lyricsValues);
    const targetSongId = effectiveSongId;
    savingLyrics = true;
    try {
      const updated = await updateSongLyrics(targetSongId, payload);
      const nextValues: LyricsEditValues = {
        syncedLyrics: updated.synced ?? '',
        plainLyrics: updated.plain ?? '',
        isInstrumental: Boolean(updated.isInstrumental || updated.lyricsStatus === 'Instrumental')
      };
      lyricsValues = nextValues;
      lyricsBaseline = { ...nextValues };
      lyricsDirtyFields = new Set();
      songsStore.applySongPatch(targetSongId, {
        lyricsStatus: updated.lyricsStatus,
        isInstrumental: updated.isInstrumental ?? false,
        hasSyncedLyrics: Boolean(updated.synced),
        hasPlainLyrics: Boolean(updated.plain),
        libraryBuildStatus: updated.libraryBuildStatus
      });
      void songsStore.loadSongs({ silent: true });
      onsaved?.({ lyrics: updated });
      toast.success('Lyrics saved', {
        description: updated.retagQueued
          ? 'Updated lyrics and queued library re-tagging.'
          : 'Updated track lyrics.'
      });
      if (!tagsDirty) {
        open = false;
      }
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Could not save lyrics.';
      lyricsError = msg;
      toast.error('Could not save lyrics', { description: msg });
    } finally {
      savingLyrics = false;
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

{#snippet textField(field: StringTagField, idSuffix: string, label: string, placeholder?: string)}
  <div>
    <Label for="{uid}-{idSuffix}" class="text-muted-foreground mb-1 block text-xs font-medium">
      {label}
    </Label>
    <Input
      id="{uid}-{idSuffix}"
      type="text"
      {placeholder}
      bind:value={values[field]}
      oninput={() => markDirty(field)}
      busy={saving}
      class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
    />
  </div>
{/snippet}

{#snippet numericField(field: NumericTagField, idSuffix: string, label: string)}
  <div>
    <Label for="{uid}-{idSuffix}" class="text-muted-foreground mb-1 block text-xs font-medium">
      {label}
    </Label>
    <Input
      bind:ref={numericInputs[field]}
      id="{uid}-{idSuffix}"
      type="text"
      inputmode="numeric"
      placeholder="None"
      bind:value={values[field]}
      oninput={() => {
        markDirty(field);
        clearFieldError(field);
      }}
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
        'bg-popover text-popover-foreground border-separator data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-x-0 bottom-0 flex max-h-[92svh] w-full flex-col rounded-t-2xl border-t shadow-[0_8px_24px_rgb(0_0_0/0.14)] duration-150 focus-visible:outline-hidden md:inset-y-0 md:right-0 md:left-auto md:max-h-none md:w-[440px] md:rounded-none md:border-t-0 md:border-l',
        nested ? 'z-[70]' : 'z-50',
        nested ? mediaAppearance() : undefined
      )}
    >
      <div class="border-separator shrink-0 border-b px-6 pt-4 pb-3.5">
        <div class="flex items-start justify-between gap-3">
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
            disabled={busy}
            onclick={requestClose}
            class="text-muted-foreground hover:text-foreground -mr-1.5 size-8 shrink-0 rounded-lg"
          >
            <X class="size-4" />
          </Button>
        </div>

        <div class="mt-3">
          <SegmentedControl
            items={SHEET_TABS}
            bind:value={activeTab}
            role="tablist"
            idPrefix="{uid}-tabs"
            label="Track editor sections"
            disabled={busy}
          />
        </div>
      </div>

      {#if activeTab === 'tags'}
        <form
          bind:this={formEl}
          onsubmit={handleSaveTags}
          onfocusin={handleFormFocusIn}
          {...tabpanelProps(`${uid}-tabs`, 'tags')}
          class="flex min-h-0 flex-1 flex-col"
        >
          <div class="min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
            <!-- Cover art preview + upload dropzone -->
            <div class="flex items-start gap-4">
              <Cover
                artist={values.artist || 'Unknown'}
                title={values.album || values.title || 'Track'}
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

            <!-- Core tag inputs -->
            <div class="space-y-3.5">
              {@render textField('title', 'title', 'Title')}
              {@render textField('artist', 'artist', 'Artist')}
              {@render textField('albumArtist', 'album-artist', 'Album artist')}
              {@render textField('album', 'album', 'Album')}

              <div class="grid grid-cols-2 gap-3">
                {@render numericField('year', 'year', 'Year')}
                {@render numericField('trackNumber', 'track-number', 'Track #')}
              </div>

              <div class="grid grid-cols-2 gap-3">
                {@render numericField('discNumber', 'disc-number', 'Disc #')}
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
                  {@render textField('composer', 'composer', 'Composer')}

                  <div class="grid grid-cols-2 gap-3">
                    {@render textField('label', 'label', 'Label')}
                    {@render textField('catalogNumber', 'catalog-number', 'Catalog #')}
                  </div>

                  {@render textField('releaseDate', 'release-date', 'Release date', 'YYYY-MM-DD')}

                  <div class="grid grid-cols-2 gap-3">
                    {@render textField('artistSort', 'artist-sort', 'Artist sort')}
                    {@render textField('albumArtistSort', 'album-artist-sort', 'Album artist sort')}
                  </div>

                  <div class="flex items-center justify-between gap-3 pt-1">
                    <Label
                      for="{uid}-compilation"
                      class="text-foreground cursor-pointer text-sm font-normal"
                    >
                      Compilation
                    </Label>
                    <Switch
                      id="{uid}-compilation"
                      bind:checked={values.isCompilation}
                      onCheckedChange={() => markDirty('isCompilation')}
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
            <Button type="submit" busy={saving || uploadingCover} class="gap-1.5 rounded-full px-5">
              {#if saving}
                <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
              {/if}
              Save changes
            </Button>
          </div>
        </form>
      {:else}
        <form
          bind:this={formEl}
          onsubmit={handleSaveLyrics}
          onfocusin={handleFormFocusIn}
          {...tabpanelProps(`${uid}-tabs`, 'lyrics')}
          class="flex min-h-0 flex-1 flex-col"
        >
          <div class="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto px-6 py-5">
            <div class="flex items-center justify-between gap-3">
              <div>
                <Label
                  for="{uid}-instrumental"
                  class="text-foreground cursor-pointer text-sm font-medium"
                >
                  Instrumental
                </Label>
                <p class="text-muted-foreground text-xs">
                  Mark this track as having no sung vocals.
                </p>
              </div>
              <Switch
                id="{uid}-instrumental"
                bind:checked={lyricsValues.isInstrumental}
                onCheckedChange={() => markLyricsDirty('isInstrumental')}
                disabled={savingLyrics}
              />
            </div>

            <SegmentedControl
              items={LYRICS_MODES}
              bind:value={lyricsMode}
              role="radiogroup"
              label="Lyrics format"
              disabled={savingLyrics || lyricsValues.isInstrumental}
              onValueChange={() => {
                lyricsModeTouched = true;
              }}
            />

            <div class="flex min-h-0 flex-1 flex-col gap-1.5">
              <div class="flex items-center justify-between gap-2">
                <Label for="{uid}-lyrics-editor" class="text-muted-foreground text-xs font-medium">
                  {lyricsMode === 'synced' ? 'Synced lyrics (.lrc)' : 'Plain lyrics'}
                </Label>
                <span
                  class={cn(
                    'text-nav-xs tabular-nums',
                    lyricsOverLimit ? 'text-destructive-text' : 'text-muted-foreground'
                  )}
                >
                  {#if loadingLyrics}
                    Loading…
                  {:else}
                    {activeLyricsText.length.toLocaleString()} / {MAX_LYRICS_CHARACTERS.toLocaleString()}
                  {/if}
                </span>
              </div>

              {#if lyricsMode === 'synced'}
                <Textarea
                  id="{uid}-lyrics-editor"
                  bind:value={lyricsValues.syncedLyrics}
                  oninput={() => markLyricsDirty('syncedLyrics')}
                  disabled={savingLyrics || lyricsValues.isInstrumental}
                  placeholder="[00:15.00] First line of lyrics&#10;[00:20.50] Second line of lyrics"
                  rows={14}
                  class="bg-secondary focus-visible:bg-background min-h-[260px] flex-1 resize-y font-mono text-xs leading-relaxed"
                />
              {:else}
                <Textarea
                  id="{uid}-lyrics-editor"
                  bind:value={lyricsValues.plainLyrics}
                  oninput={() => markLyricsDirty('plainLyrics')}
                  disabled={savingLyrics || lyricsValues.isInstrumental}
                  placeholder="Paste or enter track lyrics..."
                  rows={14}
                  class="bg-secondary focus-visible:bg-background min-h-[260px] flex-1 resize-y font-mono text-xs leading-relaxed"
                />
              {/if}
            </div>

            {#if lyricsError}
              <p class="text-destructive-text text-xs" role="alert">{lyricsError}</p>
            {/if}

            <p class="text-muted-foreground text-xs">
              Saving updates stored lyrics and queues library re-tagging.
            </p>
          </div>

          <div
            class="border-separator bg-popover flex shrink-0 items-center justify-end gap-3 border-t px-6 py-4"
          >
            <Button
              type="button"
              variant="secondary"
              onclick={requestClose}
              disabled={savingLyrics}
              class="rounded-lg px-4"
            >
              Cancel
            </Button>
            <Button
              type="submit"
              busy={savingLyrics}
              disabled={lyricsOverLimit}
              class="gap-1.5 rounded-full px-5"
            >
              {#if savingLyrics}
                <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
              {/if}
              Save lyrics
            </Button>
          </div>
        </form>
      {/if}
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
          You have unsaved edits for {discardTrackName}. Closing now will lose those changes.
        {:else}
          You have unsaved edits. Closing now will lose those changes.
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

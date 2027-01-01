<script lang="ts">
  import { untrack } from 'svelte';
  import { ChevronDown } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import {
    SegmentedControl,
    tabpanelProps,
    type SegmentedControlItem
  } from '#lib/components/ui/segmented-control/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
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
  import { cn } from '#lib/utils.ts';
  import CoverUploadField from './CoverUploadField.svelte';
  import MetadataEditDrawer from './MetadataEditDrawer.svelte';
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

  const MAX_LYRICS_CHARACTERS = 131_072;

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
  /** Saving replaces both lyric fields, so nothing is editable until the stored ones are here. */
  let lyricsLoad = $state<'loading' | 'ready' | 'failed'>('loading');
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
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let numericInputs = $state<Record<NumericTagField, HTMLInputElement | null>>({
    year: null,
    trackNumber: null,
    discNumber: null,
    totalDiscs: null
  });
  let wasOpen = false;
  let hydrateSeq = 0;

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

  async function loadLyrics(id: number, seq: number) {
    lyricsLoad = 'loading';
    try {
      const lyrics = await fetchTrackLyrics(id);
      if (seq !== hydrateSeq || !open) return;
      const merged = mergeHydratedLyrics(lyricsValues, lyricsBaseline, lyricsDirtyFields, lyrics);
      lyricsValues = merged.values;
      lyricsBaseline = merged.baseline;
      if (!lyricsModeTouched) {
        lyricsMode = defaultLyricsMode(merged.values);
      }
      lyricsLoad = 'ready';
    } catch {
      if (seq === hydrateSeq) lyricsLoad = 'failed';
    }
  }

  $effect(() => {
    if (!open) {
      wasOpen = false;
      hydrateSeq += 1;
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
    lyricsError = null;
    snapshotTitle = snapshot.snapshotTitle;
    snapshotArtist = snapshot.snapshotArtist;
    snapshotFileName = snapshot.snapshotFileName;
    hasDestination = snapshot.hasDestination;
    coverError = null;
    formError = null;
    uploadedCoverVersion = null;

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

    void loadLyrics(snapshot.songId, seq);
  });

  function clearFieldError(field: NumericTagField) {
    if (formError?.field === field) {
      formError = null;
    }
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
    if (savingLyrics || lyricsLoad !== 'ready') return;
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

  async function handleCoverUpload(file: File) {
    const targetSongId = effectiveSongId;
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
      toast.error('Could not update cover', { description: msg });
      throw err;
    }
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

<MetadataEditDrawer
  bind:open
  title="Edit track"
  subtitle={trackSubtitle}
  dataSlot="edit-track-drawer"
  subtitleDataSlot="edit-track-subtitle"
  {nested}
  saving={busy}
  {hasUnsavedChanges}
  saveBusy={busy || (activeTab === 'tags' && uploadingCover)}
  saveDisabled={activeTab === 'lyrics' && (lyricsLoad !== 'ready' || lyricsOverLimit)}
  footerNote={
    activeTab === 'tags'
      ? 'Saving locks manual approval and re-tags the library file.'
      : 'Saving updates stored lyrics and queues library re-tagging.'
  }
  saveLabel={activeTab === 'lyrics' ? 'Save lyrics' : 'Save changes'}
  panel={tabpanelProps(`${uid}-tabs`, activeTab)}
  discardDescription={
    discardTrackName
      ? `You have unsaved edits for ${discardTrackName}. Closing now will lose those changes.`
      : 'You have unsaved edits. Closing now will lose those changes.'
  }
  onsubmit={activeTab === 'tags' ? handleSaveTags : handleSaveLyrics}
>
  {#snippet header()}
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
  {/snippet}

  {#if activeTab === 'tags'}
    <CoverUploadField
      artist={values.artist || 'Unknown'}
      title={values.album || values.title || 'Track'}
      {coverUrl}
      disabled={!hasDestination}
      disabledMessage="Available after this track is built into the library"
      bind:uploading={uploadingCover}
      bind:error={coverError}
      onupload={handleCoverUpload}
    />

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
  {:else}
    <div class="flex min-h-0 flex-col gap-4">
      <div class="flex items-center justify-between gap-3">
        <div>
          <Label
            for="{uid}-instrumental"
            class="text-foreground cursor-pointer text-sm font-medium"
          >
            Instrumental
          </Label>
          <p class="text-muted-foreground text-xs">Mark this track as having no sung vocals.</p>
        </div>
        <Switch
          id="{uid}-instrumental"
          bind:checked={lyricsValues.isInstrumental}
          onCheckedChange={() => markLyricsDirty('isInstrumental')}
          disabled={savingLyrics || lyricsLoad !== 'ready'}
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
            {#if lyricsLoad === 'loading'}
              Loading…
            {:else if lyricsLoad === 'ready'}
              {activeLyricsText.length.toLocaleString()} / {MAX_LYRICS_CHARACTERS.toLocaleString()}
            {/if}
          </span>
        </div>

        {#if lyricsMode === 'synced'}
          <Textarea
            id="{uid}-lyrics-editor"
            bind:value={lyricsValues.syncedLyrics}
            oninput={() => markLyricsDirty('syncedLyrics')}
            disabled={savingLyrics || lyricsLoad !== 'ready' || lyricsValues.isInstrumental}
            placeholder="[00:15.00] First line of lyrics&#10;[00:20.50] Second line of lyrics"
            rows={14}
            class="bg-secondary focus-visible:bg-background min-h-[260px] flex-1 resize-y font-mono text-xs leading-relaxed"
          />
        {:else}
          <Textarea
            id="{uid}-lyrics-editor"
            bind:value={lyricsValues.plainLyrics}
            oninput={() => markLyricsDirty('plainLyrics')}
            disabled={savingLyrics || lyricsLoad !== 'ready' || lyricsValues.isInstrumental}
            placeholder="Paste or enter track lyrics..."
            rows={14}
            class="bg-secondary focus-visible:bg-background min-h-[260px] flex-1 resize-y font-mono text-xs leading-relaxed"
          />
        {/if}
      </div>

      {#if lyricsLoad === 'failed'}
        <div class="flex items-center justify-between gap-2" role="alert">
          <p class="text-destructive-text text-xs">
            Could not load the stored lyrics, so they cannot be edited yet.
          </p>
          <Button
            variant="outline"
            size="sm"
            onclick={() => void loadLyrics(effectiveSongId, hydrateSeq)}
          >
            Try again
          </Button>
        </div>
      {/if}

      {#if lyricsError}
        <p class="text-destructive-text text-xs" role="alert">{lyricsError}</p>
      {/if}
    </div>
  {/if}
</MetadataEditDrawer>

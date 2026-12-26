<script lang="ts">
  import { toast } from 'svelte-sonner';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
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
  import CoverUploadField from './CoverUploadField.svelte';
  import MetadataEditDrawer from './MetadataEditDrawer.svelte';
  import { toSongMetadataPatch } from './metadata-edit-helpers.ts';
  import {
    NumericTagError,
    buildUpdateMetadataPayload,
    createEmptyTagValues,
    formatTrackSubtitle,
    hasUnsavedTagChanges,
    mergeHydratedDetail,
    seedTrackSnapshot,
    type NumericTagFlags,
    type TagField,
    type TagValues,
    type TrackEditInitial
  } from './edit-track-sheet-state.ts';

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
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let numericInputs = $state<Record<NumericField, HTMLInputElement | null>>({
    year: null,
    trackNumber: null,
    discNumber: null
  });
  let hydrateSeq = 0;

  $effect(() => {
    if (!open) {
      hydrateSeq += 1;
    }
  });

  const hasUnsavedChanges = $derived(hasUnsavedTagChanges(values, baseline));
  const trackSubtitle = $derived(
    formatTrackSubtitle(snapshotTitle, snapshotArtist, snapshotFileName)
  );
  const discardTrackName = $derived(snapshotTitle.trim() || snapshotFileName.trim());
  const discardDescription = $derived(
    discardTrackName
      ? `You have unsaved tag edits for ${discardTrackName}. Closing now will lose those changes.`
      : 'You have unsaved tag edits. Closing now will lose those changes.'
  );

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

  function resetSheet() {
    const id = songId;
    const store = songsStore.songsById.get(id) ?? null;
    const snapshot = seedTrackSnapshot(id, store, initial);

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
  }

  function clearFieldError(field: NumericField) {
    if (formError?.field === field) {
      formError = null;
    }
  }

  async function handleSave(event: SubmitEvent) {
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
      songsStore.applySongPatch(targetSongId, toSongMetadataPatch(updated));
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

{#snippet textField(field: Exclude<TagField, NumericField>, idSuffix: string, label: string)}
  <div>
    <Label for="{uid}-{idSuffix}" class="text-muted-foreground mb-1 block text-xs font-medium">
      {label}
    </Label>
    <Input
      id="{uid}-{idSuffix}"
      type="text"
      bind:value={values[field]}
      oninput={() => markDirty(field)}
      busy={saving}
      class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
    />
  </div>
{/snippet}

{#snippet numericField(field: NumericField, idSuffix: string, label: string)}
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
  {saving}
  {hasUnsavedChanges}
  saveBusy={saving || uploadingCover}
  saveDisabled={false}
  footerNote="Saving locks manual approval and re-tags the library file."
  {discardDescription}
  onsubmit={handleSave}
  onreset={resetSheet}
>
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

  <!-- Grouped tag inputs -->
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
      {@render textField('genre', 'genre', 'Genre')}
    </div>
  </div>

  {#if formError}
    <p id="{uid}-form-error" class="text-destructive-text text-xs" role="alert">
      {formError.message}
    </p>
  {/if}
</MetadataEditDrawer>

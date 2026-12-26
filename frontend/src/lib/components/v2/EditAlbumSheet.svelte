<script lang="ts">
  import { toast } from 'svelte-sonner';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import {
    coverUrlForSong,
    getSongCoverUrl,
    updateAlbumMetadata,
    uploadAlbumCover,
    type AlbumSummary,
    type UpdateAlbumMetadataRequest
  } from '#lib/api-client.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import CoverUploadField from './CoverUploadField.svelte';
  import MetadataEditDrawer from './MetadataEditDrawer.svelte';
  import { toSongMetadataPatch } from './metadata-edit-helpers.ts';
  import {
    AlbumNumericTagError,
    buildUpdateAlbumMetadataPayload,
    createEmptyAlbumMixedFlags,
    createEmptyAlbumTagValues,
    formatAlbumSubtitle,
    hasUnsavedAlbumChanges,
    seedAlbumSnapshot,
    type AlbumMixedFlags,
    type AlbumTagValues
  } from './edit-album-sheet-state.ts';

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

  type FormError = {
    field: 'year' | null;
    message: string;
  };

  let saving = $state(false);
  let uploadingCover = $state(false);
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let yearInputEl = $state<HTMLInputElement | null>(null);

  const hasUnsavedChanges = $derived(hasUnsavedAlbumChanges(values, baseline));
  const albumSubtitle = $derived(formatAlbumSubtitle(snapshotTitle, snapshotArtist, trackCount));
  const footerNote = $derived(
    `Only modified fields are updated across all ${trackCount} ${trackCount === 1 ? 'track' : 'tracks'}. Saving locks manual approval and queues re-tagging.`
  );
  const discardDescription = $derived(
    snapshotTitle
      ? `You have unsaved album tag edits for ${snapshotTitle}. Closing now will lose those changes.`
      : 'You have unsaved album tag edits. Closing now will lose those changes.'
  );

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

  function resetSheet() {
    const liveTracks = album.songs.map((s) => songsStore.songsById.get(s.id) ?? s);
    const snapshot = seedAlbumSnapshot(liveTracks, album.title, album.artist);

    songIds = snapshot.songIds;
    coverSongId = snapshot.coverSongId;
    values = snapshot.values;
    baseline = snapshot.baseline;
    mixed = snapshot.mixed;
    snapshotTitle = snapshot.snapshotTitle;
    snapshotArtist = snapshot.snapshotArtist;
    trackCount = snapshot.trackCount;
    hasDestination = snapshot.hasDestination;
    coverError = null;
    formError = null;
    uploadedCoverVersion = null;
  }

  function clearYearError() {
    if (formError?.field === 'year') {
      formError = null;
    }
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
      if (field === 'year') yearInputEl?.focus();
      return;
    }

    saving = true;
    try {
      const res = await updateAlbumMetadata(payload);
      for (const updated of res.songs) {
        songsStore.applySongPatch(updated.id, toSongMetadataPatch(updated));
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

  async function handleCoverUpload(file: File) {
    if (songIds.length === 0) return;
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
      toast.error('Could not update album cover', { description: msg });
      throw err;
    }
  }
</script>

{#snippet textField(
  field: 'album' | 'albumArtist' | 'artist' | 'genre',
  idSuffix: string,
  label: string,
  mixedLabel = 'Mixed values'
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
      placeholder={mixed[field] ? 'Multiple values' : undefined}
      bind:value={values[field]}
      busy={saving}
      class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
    />
  </div>
{/snippet}

<MetadataEditDrawer
  bind:open
  title="Edit album"
  subtitle={albumSubtitle}
  dataSlot="edit-album-drawer"
  subtitleDataSlot="edit-album-subtitle"
  {saving}
  {hasUnsavedChanges}
  saveBusy={saving}
  saveDisabled={uploadingCover || !hasUnsavedChanges}
  {footerNote}
  {discardDescription}
  onsubmit={handleSave}
  onreset={resetSheet}
>
  <CoverUploadField
    artist={values.albumArtist || values.artist || snapshotArtist || 'Unknown'}
    title={values.album || snapshotTitle || 'Album'}
    {coverUrl}
    disabled={!hasDestination}
    disabledMessage="Available after this album is built into the library"
    bind:uploading={uploadingCover}
    bind:error={coverError}
    onupload={handleCoverUpload}
  />

  <!-- Shared album tag inputs (per-track fields like Title, Track #, Disc # are excluded) -->
  <div class="space-y-3.5">
    {@render textField('album', 'album', 'Album')}
    {@render textField('albumArtist', 'album-artist', 'Album artist')}
    {@render textField('artist', 'artist', 'Artist')}

    <div class="grid grid-cols-2 gap-3">
      <div>
        <div class="mb-1 flex items-center justify-between gap-2">
          <Label for="{uid}-year" class="text-muted-foreground text-xs font-medium">Year</Label>
          {#if mixed.year && values.year === ''}
            <span class="text-muted-foreground-dim text-nav-xs">Mixed</span>
          {/if}
        </div>
        <Input
          bind:ref={yearInputEl}
          id="{uid}-year"
          type="text"
          inputmode="numeric"
          placeholder={mixed.year ? 'Multiple values' : 'None'}
          bind:value={values.year}
          oninput={clearYearError}
          busy={saving}
          aria-invalid={formError?.field === 'year' || undefined}
          aria-describedby={formError?.field === 'year' ? `${uid}-form-error` : undefined}
          class="bg-secondary focus-visible:bg-background h-9 rounded-lg"
        />
      </div>
      {@render textField('genre', 'genre', 'Genre', 'Mixed')}
    </div>
  </div>

  {#if formError}
    <p id="{uid}-form-error" class="text-destructive-text text-xs" role="alert">
      {formError.message}
    </p>
  {/if}
</MetadataEditDrawer>

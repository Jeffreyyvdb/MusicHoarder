<script lang="ts">
  import { untrack } from 'svelte';
  import { ChevronDown } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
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
  import CoverUploadField from './CoverUploadField.svelte';
  import MetadataEditDrawer from './MetadataEditDrawer.svelte';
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
  let coverError = $state<string | null>(null);
  let formError = $state<FormError | null>(null);
  let uploadedCoverVersion = $state<string | null>(null);
  let numericInputs = $state<Record<AlbumNumericField, HTMLInputElement | null>>({
    year: null,
    totalDiscs: null
  });
  let wasOpen = false;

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
  });

  function clearNumericError(field: AlbumNumericField) {
    if (formError?.field === field) {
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
  footerNote={`Only modified fields are updated across all ${trackCount} ${trackCount === 1 ? 'track' : 'tracks'}. Saving locks manual approval and queues re-tagging.`}
  discardDescription={
    snapshotTitle
      ? `You have unsaved album tag edits for ${snapshotTitle}. Closing now will lose those changes.`
      : 'You have unsaved album tag edits. Closing now will lose those changes.'
  }
  onsubmit={handleSave}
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
</MetadataEditDrawer>

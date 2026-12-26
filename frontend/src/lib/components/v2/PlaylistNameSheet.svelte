<script lang="ts">
  import { untrack } from 'svelte';
  import { resolvePlaylistCoverUrl } from '#lib/api/playlists.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { ImagePlus, Loader2, Trash2 } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';

  const MAX_COVER_BYTES = 10 * 1024 * 1024;
  const MAX_DESCRIPTION_LENGTH = 500;

  // Name a playlist ("New Playlist") or edit its details ("Edit Playlist"). iOS sheet conventions,
  // like Add from link: Cancel leading, the one prominent action trailing, fields as inset-grouped
  // cells at 16px so iOS never zooms on focus. The sheet stays open on a failure and says why.
  type Props = {
    open?: boolean;
    title: string;
    actionLabel: string;
    /** The name the field starts with (an edit's current name). */
    initialName?: string;
    /** Show the optional description textarea when true. */
    allowDescription?: boolean;
    /** Starting description text when editing a playlist's details. */
    initialDescription?: string;
    /** Current custom cover URL, if any. */
    coverUrl?: string | null;
    /** Enables custom cover upload controls when provided. */
    onUploadCover?: (file: File) => Promise<void>;
    /** Called to remove the current custom cover image. */
    onRemoveCover?: () => Promise<void>;
    description?: string;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
    /** Resolves when done; a throw keeps the sheet open with the message. */
    onsubmit: (name: string, description?: string) => Promise<void>;
  };

  let {
    open = $bindable(false),
    title,
    actionLabel,
    initialName = '',
    allowDescription = false,
    initialDescription = '',
    coverUrl = null,
    onUploadCover,
    onRemoveCover,
    description,
    nested = false,
    onsubmit
  }: Props = $props();

  let name = $state('');
  let playlistDescription = $state('');
  let saving = $state(false);
  let uploadingCover = $state(false);
  let removingCover = $state(false);
  let error = $state<string | null>(null);
  let coverError = $state<string | null>(null);
  let input = $state<HTMLInputElement | null>(null);
  let fileInput = $state<HTMLInputElement | null>(null);
  const uid = $props.id();
  const errorId = `${uid}-error`;
  const coverErrorId = `${uid}-cover-error`;

  $effect(() => {
    if (open) {
      // Untracked: a cover upload or a refresh while the sheet is open must not undo the typing.
      name = untrack(() => initialName);
      playlistDescription = untrack(() => initialDescription);
      error = null;
      coverError = null;
      saving = false;
      uploadingCover = false;
      removingCover = false;
    }
  });

  const resolvedCoverUrl = $derived(resolvePlaylistCoverUrl(coverUrl));
  const coverBusy = $derived(uploadingCover || removingCover);
  const nameChanged = $derived(name.trim() !== initialName.trim());
  const descriptionChanged = $derived(
    allowDescription && playlistDescription.trim() !== initialDescription.trim()
  );
  const canSave = $derived(
    !saving && !coverBusy && name.trim().length > 0 && (nameChanged || descriptionChanged)
  );

  async function submit() {
    if (!canSave) return;
    saving = true;
    error = null;
    try {
      await onsubmit(name.trim(), allowDescription ? playlistDescription.trim() : undefined);
      open = false;
    } catch (err) {
      error = err instanceof Error ? err.message : 'Something went wrong.';
    } finally {
      saving = false;
    }
  }

  async function handleFileChange(event: Event) {
    const target = event.currentTarget as HTMLInputElement;
    const file = target.files?.[0];
    target.value = '';
    if (!file || !onUploadCover) return;
    if (file.size > MAX_COVER_BYTES) {
      coverError = 'Cover image must be 10 MB or smaller.';
      return;
    }
    uploadingCover = true;
    coverError = null;
    try {
      await onUploadCover(file);
    } catch (err) {
      coverError = err instanceof Error ? err.message : 'Could not upload cover image.';
    } finally {
      uploadingCover = false;
    }
  }

  async function handleRemoveCover() {
    if (!onRemoveCover || coverBusy) return;
    removingCover = true;
    coverError = null;
    try {
      await onRemoveCover();
    } catch (err) {
      coverError = err instanceof Error ? err.message : 'Could not remove cover image.';
    } finally {
      removingCover = false;
    }
  }
</script>

<BottomSheet.Root
  bind:open
  {nested}
  class={nested ? mediaAppearance() : undefined}
  {title}
  {description}
  onOpenAutoFocus={(e) => {
    e.preventDefault();
    input?.focus();
    input?.select();
  }}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (open = false)}>Cancel</BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={submit} disabled={!canSave}>
      {#if saving}
        <Loader2 class="size-4 animate-spin" />
      {/if}
      {actionLabel}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-4 pt-1 pb-2">
    {#if onUploadCover}
      <GroupedList.Section
        header="Cover"
        footer={coverError ?? 'JPEG, PNG, WebP, GIF, or BMP up to 10 MB.'}
        footerId={coverError ? coverErrorId : undefined}
        footerRole={coverError ? 'alert' : undefined}
      >
        <GroupedList.Row>
          <div class="flex w-full items-center gap-3 py-2">
            <div
              class="bg-muted grid size-16 shrink-0 place-items-center overflow-hidden rounded-lg"
            >
              {#if resolvedCoverUrl}
                <img src={resolvedCoverUrl} alt="" class="size-full object-cover" />
              {:else}
                <ImagePlus class="text-muted-foreground size-6" aria-hidden="true" />
              {/if}
            </div>
            <div class="flex min-w-0 flex-1 flex-wrap items-center gap-2">
              <input
                bind:this={fileInput}
                type="file"
                accept="image/jpeg,image/png,image/webp,image/gif,image/bmp"
                class="sr-only"
                tabindex="-1"
                aria-label="Choose playlist cover image"
                onchange={(e) => void handleFileChange(e)}
              />
              <Button
                type="button"
                variant="secondary"
                size="sm"
                busy={uploadingCover}
                disabled={removingCover || saving}
                onclick={() => fileInput?.click()}
              >
                {#if uploadingCover}
                  <Loader2 class="size-4 animate-spin" aria-hidden="true" />
                {:else}
                  <ImagePlus class="size-4" aria-hidden="true" />
                {/if}
                {resolvedCoverUrl ? 'Change cover' : 'Choose cover'}
              </Button>
              {#if resolvedCoverUrl && onRemoveCover}
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  busy={removingCover}
                  disabled={uploadingCover || saving}
                  class="text-destructive hover:text-destructive"
                  onclick={() => void handleRemoveCover()}
                >
                  {#if removingCover}
                    <Loader2 class="size-4 animate-spin" aria-hidden="true" />
                  {:else}
                    <Trash2 class="size-4" aria-hidden="true" />
                  {/if}
                  Remove
                </Button>
              {/if}
            </div>
          </div>
        </GroupedList.Row>
      </GroupedList.Section>
    {/if}

    <GroupedList.Section
      header={allowDescription || onUploadCover ? 'Name' : undefined}
      footer={error ?? undefined}
      footerId={error ? errorId : undefined}
      footerRole={error ? 'alert' : undefined}
    >
      <GroupedList.Row>
        <input
          bind:this={input}
          bind:value={name}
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
              void submit();
            }
          }}
        />
      </GroupedList.Row>
    </GroupedList.Section>

    {#if allowDescription}
      <GroupedList.Section
        header="Description"
        footer={`${playlistDescription.length}/${MAX_DESCRIPTION_LENGTH}`}
      >
        <GroupedList.Row>
          <textarea
            bind:value={playlistDescription}
            maxlength={MAX_DESCRIPTION_LENGTH}
            rows={3}
            autocapitalize="sentences"
            aria-label="Playlist description"
            placeholder="Add an optional description"
            class="placeholder:text-muted-foreground text-body w-full min-w-0 resize-none bg-transparent py-2.5 focus-visible:outline-hidden md:py-1.5 md:text-sm"
          ></textarea>
        </GroupedList.Row>
      </GroupedList.Section>
    {/if}
  </div>
</BottomSheet.Root>

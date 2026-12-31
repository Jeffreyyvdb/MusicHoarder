<script lang="ts">
  import { untrack } from 'svelte';
  import { resolvePlaylistCoverUrl } from '#lib/api/playlists.ts';
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { ImagePlus, Loader2, Trash2, Undo2 } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { COVER_ACCEPT_ATTR } from './metadata-edit-helpers.ts';
  import {
    MAX_DESCRIPTION_LENGTH,
    canSavePlaylistDraft,
    commitPlaylistDraft,
    createPlaylistNameDraft,
    discardPlaylistDraft,
    resolveEffectiveCoverUrl,
    stageCoverFile,
    stageCoverRemoval,
    undoCoverEdit,
    type PlaylistNameSheetDraft,
    type PlaylistSaveResult
  } from './playlist-name-sheet-state.ts';

  // Name a playlist ("New Playlist") or edit its details ("Edit Playlist"). iOS sheet conventions,
  // like Add from link: Cancel leading, the one prominent action trailing, fields as inset-grouped
  // cells at 16px so iOS never zooms on focus. The sheet stays open on a failure and says why.
  type Props = {
    open?: boolean;
    title: string;
    /** Optional line of context rendered under the sheet header. */
    description?: string;
    actionLabel: string;
    /** Opened from inside Now Playing (z-60): lifts overlay and sheet to z-70. */
    nested?: boolean;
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
    /** Resolves when done; a throw keeps the sheet open with the message. */
    onsubmit: (name: string, description?: string) => Promise<void>;
    /** Called once after all staged edits finish saving successfully. */
    onSaved?: (result: PlaylistSaveResult) => void;
  };

  let {
    open = $bindable(false),
    title,
    description,
    actionLabel,
    nested = false,
    initialName = '',
    allowDescription = false,
    initialDescription = '',
    coverUrl = null,
    onUploadCover,
    onRemoveCover,
    onsubmit,
    onSaved
  }: Props = $props();

  let draft = $state<PlaylistNameSheetDraft>(
    untrack(() =>
      createPlaylistNameDraft({
        initialName,
        initialDescription,
        allowDescription
      })
    )
  );
  let input = $state<HTMLInputElement | null>(null);
  let fileInput = $state<HTMLInputElement | null>(null);
  const uid = $props.id();
  const errorId = `${uid}-error`;
  const coverErrorId = `${uid}-cover-error`;

  $effect(() => {
    if (open) {
      // Untracked: a refresh while the sheet is open must not undo the typing or staged cover edit.
      untrack(() => {
        draft = discardPlaylistDraft(draft);
        draft = createPlaylistNameDraft({
          initialName,
          initialDescription,
          allowDescription
        });
      });
      return () => {
        untrack(() => {
          draft = discardPlaylistDraft(draft);
        });
      };
    }
  });

  const resolvedCoverUrl = $derived(resolvePlaylistCoverUrl(coverUrl));
  const effectiveCoverUrl = $derived(resolveEffectiveCoverUrl(draft, resolvedCoverUrl));
  const canSave = $derived(canSavePlaylistDraft(draft));

  async function submit() {
    if (!canSave) return;
    draft = { ...draft, saving: true, error: null, coverError: null };
    try {
      const outcome = await commitPlaylistDraft(draft, {
        onsubmit,
        onUploadCover,
        onRemoveCover
      });
      draft = { ...outcome.draft, saving: false };
      if (outcome.ok) {
        onSaved?.(outcome.result);
        open = false;
      }
    } catch (err) {
      draft = {
        ...draft,
        saving: false,
        error: err instanceof Error ? err.message : 'Something went wrong.'
      };
    }
  }

  function handleFileChange(event: Event) {
    const target = event.currentTarget as HTMLInputElement;
    const file = target.files?.[0];
    target.value = '';
    if (!file || !onUploadCover || draft.saving) return;
    draft = stageCoverFile(draft, file);
  }

  function handleRemoveCover() {
    if (!onRemoveCover || draft.saving) return;
    draft = stageCoverRemoval(draft);
  }

  function handleUndoCover() {
    if (draft.saving) return;
    draft = undoCoverEdit(draft);
  }
</script>

{#snippet coverRemovalNotice()}
  <span class="text-warning-text">Cover will be removed when you save.</span>
{/snippet}

<BottomSheet.Root
  bind:open
  {title}
  {description}
  {nested}
  onOpenAutoFocus={(e) => {
    e.preventDefault();
    input?.focus();
    input?.select();
  }}
  onEscapeKeydown={(e) => {
    if (draft.saving) e.preventDefault();
  }}
  onInteractOutside={(e) => {
    if (draft.saving) e.preventDefault();
  }}
  onOpenChange={(nextOpen) => {
    if (!nextOpen && draft.saving) {
      open = true;
    }
  }}
>
  {#snippet leading()}
    <BottomSheet.Action disabled={draft.saving} onclick={() => (open = false)}>
      Cancel
    </BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action
      prominent
      busy={draft.saving}
      disabled={!canSave}
      onclick={() => void submit()}
    >
      {#if draft.saving}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      {actionLabel}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-4 pt-1 pb-2">
    {#if onUploadCover}
      <GroupedList.Section
        header="Cover"
        footer={
          draft.coverError
            ? draft.coverError
            : draft.pendingCover.kind === 'remove'
              ? coverRemovalNotice
              : draft.pendingCover.kind === 'upload'
                ? 'New cover will be applied when you save.'
                : 'JPEG, PNG, WebP, GIF, or BMP up to 10 MB.'
        }
        footerId={draft.coverError ? coverErrorId : undefined}
        footerRole={
          draft.coverError ? 'alert' : draft.pendingCover.kind !== 'none' ? 'status' : undefined
        }
      >
        <GroupedList.Row>
          <div class="flex w-full items-center gap-3 py-2">
            <div
              class="bg-muted grid size-16 shrink-0 place-items-center overflow-hidden rounded-lg"
            >
              {#if effectiveCoverUrl}
                <img src={effectiveCoverUrl} alt="" class="size-full object-cover" />
              {:else}
                <ImagePlus class="text-muted-foreground size-6" aria-hidden="true" />
              {/if}
            </div>
            <div class="flex min-w-0 flex-1 flex-wrap items-center gap-2">
              <input
                bind:this={fileInput}
                type="file"
                accept={COVER_ACCEPT_ATTR}
                disabled={draft.saving}
                class="sr-only"
                tabindex="-1"
                aria-label="Choose playlist cover image"
                onchange={handleFileChange}
              />
              <Button
                type="button"
                variant="secondary"
                size="sm"
                disabled={draft.saving}
                onclick={() => fileInput?.click()}
              >
                <ImagePlus class="size-4" aria-hidden="true" />
                {effectiveCoverUrl ? 'Change cover' : 'Choose cover'}
              </Button>
              {#if draft.pendingCover.kind !== 'none'}
                <Button
                  type="button"
                  variant="tinted"
                  size="sm"
                  disabled={draft.saving}
                  onclick={handleUndoCover}
                >
                  <Undo2 class="size-4" aria-hidden="true" />
                  Undo
                </Button>
              {:else if resolvedCoverUrl && onRemoveCover}
                <Button
                  type="button"
                  variant="ghost"
                  size="sm"
                  disabled={draft.saving}
                  class="text-destructive-text hover:text-destructive-text"
                  onclick={handleRemoveCover}
                >
                  <Trash2 class="size-4" aria-hidden="true" />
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
      footer={draft.error ?? undefined}
      footerId={draft.error ? errorId : undefined}
      footerRole={draft.error ? 'alert' : undefined}
    >
      <GroupedList.Row>
        <input
          bind:this={input}
          bind:value={draft.name}
          type="text"
          maxlength={200}
          autocapitalize="sentences"
          autocomplete="off"
          enterkeyhint="done"
          aria-label="Playlist name"
          aria-invalid={Boolean(draft.error)}
          aria-describedby={draft.error ? errorId : undefined}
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
        footer={`${draft.description.length}/${MAX_DESCRIPTION_LENGTH}`}
      >
        <GroupedList.Row>
          <textarea
            bind:value={draft.description}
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

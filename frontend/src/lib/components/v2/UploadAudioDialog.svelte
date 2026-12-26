<script lang="ts">
  import { untrack } from 'svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { CircleCheck, FileAudio, RotateCw } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import { ApiError } from '#lib/api/core.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { uploadAudioDialog } from '#lib/stores/upload-audio-dialog.svelte.ts';
  import {
    AUDIO_ACCEPT_ATTR,
    formatUploadBytes,
    isSupportedAudioFile,
    uploadAudioFile
  } from '#lib/upload-audio.ts';

  type UploadItemStatus = 'waiting' | 'uploading' | 'done' | 'error';

  interface UploadItem {
    id: number;
    file: File;
    name: string;
    size: number;
    status: UploadItemStatus;
    progress: number;
    errorMessage: string | null;
    retryable: boolean;
  }

  const admin = $derived(isAdmin(page.data.user));

  let items = $state<UploadItem[]>([]);
  let isDragOver = $state(false);
  let fileInput = $state<HTMLInputElement | null>(null);
  let nextId = 1;
  let pumpRunning = false;
  let activeAbort: AbortController | null = null;

  const validItems = $derived(items.filter((item) => item.status !== 'error' || item.retryable));
  const doneCount = $derived(items.filter((item) => item.status === 'done').length);
  const uploadingCount = $derived(items.filter((item) => item.status === 'uploading').length);
  const waitingCount = $derived(items.filter((item) => item.status === 'waiting').length);

  const summaryText = $derived.by(() => {
    if (items.length === 0) {
      return 'FLAC, MP3, M4A, OGG, WAV, WMA, AAC, OPUS, or AIFF';
    }
    if (doneCount > 0) {
      const total = validItems.length;
      const trackWord = total === 1 ? 'track' : 'tracks';
      return `${doneCount} of ${total} ${trackWord} staged · Scan triggered automatically`;
    }
    if (uploadingCount > 0 || waitingCount > 0) {
      const total = validItems.length;
      return `Uploading ${Math.max(1, uploadingCount)} of ${total}…`;
    }
    return 'No supported audio files staged';
  });

  function enqueueFiles(fileList: readonly File[]): void {
    if (fileList.length === 0) return;

    const added: UploadItem[] = fileList.map((file) => {
      const supported = isSupportedAudioFile(file.name);
      return {
        id: nextId++,
        file,
        name: file.name,
        size: file.size,
        status: supported ? 'waiting' : 'error',
        progress: 0,
        errorMessage: supported ? null : 'Unsupported format',
        retryable: false
      };
    });

    items = [...items, ...added];
    void pumpQueue();
  }

  async function pumpQueue(): Promise<void> {
    if (pumpRunning) return;
    pumpRunning = true;
    try {
      while (uploadAudioDialog.isOpen) {
        const next = items.find((item) => item.status === 'waiting');
        if (!next) break;
        await uploadOne(next.id);
      }
    } finally {
      pumpRunning = false;
    }
  }

  async function uploadOne(id: number): Promise<void> {
    const target = items.find((item) => item.id === id);
    if (!target) return;

    updateItem(id, { status: 'uploading', progress: 0, errorMessage: null, retryable: false });
    const controller = new AbortController();
    activeAbort = controller;

    try {
      await uploadAudioFile(target.file, {
        signal: controller.signal,
        onProgress: (fraction) => {
          updateItem(id, { progress: Math.round(fraction * 100) });
        }
      });
      updateItem(id, { status: 'done', progress: 100, errorMessage: null, retryable: false });
    } catch (err) {
      if (err instanceof DOMException && err.name === 'AbortError') {
        return;
      }
      const message =
        err instanceof ApiError
          ? err.message
          : err instanceof Error
            ? err.message
            : 'Upload failed';
      const nonRetryable =
        err instanceof ApiError &&
        (err.status === 413 || err.status === 415 || err.status === 422 || err.status === 403);
      updateItem(id, {
        status: 'error',
        errorMessage: message,
        retryable: !nonRetryable
      });
    } finally {
      if (activeAbort === controller) {
        activeAbort = null;
      }
    }
  }

  function updateItem(id: number, patch: Partial<UploadItem>): void {
    items = items.map((item) => (item.id === id ? { ...item, ...patch } : item));
  }

  function retryItem(id: number): void {
    updateItem(id, { status: 'waiting', progress: 0, errorMessage: null, retryable: false });
    void pumpQueue();
  }

  function onFileInputChange(event: Event): void {
    const input = event.currentTarget as HTMLInputElement;
    const files = input.files ? [...input.files] : [];
    input.value = '';
    enqueueFiles(files);
  }

  function onDropzoneDragOver(event: DragEvent): void {
    if (!event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    isDragOver = true;
  }

  function onDropzoneDragLeave(event: DragEvent): void {
    const current = event.currentTarget as HTMLElement;
    const related = event.relatedTarget as Node | null;
    if (related && current.contains(related)) return;
    isDragOver = false;
  }

  function onDropzoneDrop(event: DragEvent): void {
    event.preventDefault();
    event.stopPropagation();
    isDragOver = false;
    const files = event.dataTransfer?.files ? [...event.dataTransfer.files] : [];
    enqueueFiles(files);
  }

  function closeDialog(): void {
    uploadAudioDialog.close();
  }

  async function openPipeline(): Promise<void> {
    uploadAudioDialog.close();
    await goto('/pipeline');
  }

  // Consume files handed over from the global drag-and-drop overlay whenever the sheet opens
  // or receives additional dropped files.
  $effect(() => {
    const open = uploadAudioDialog.isOpen;
    const seq = uploadAudioDialog.seq;
    void seq;
    if (!open) {
      activeAbort?.abort();
      activeAbort = null;
      items = [];
      isDragOver = false;
      return;
    }
    untrack(() => {
      const pending = uploadAudioDialog.consumePendingFiles();
      if (pending.length > 0) {
        enqueueFiles(pending);
      }
    });
  });
</script>

<BottomSheet.Root
  bind:open={uploadAudioDialog.isOpen}
  title="Upload audio files"
  class="md:max-w-xl"
>
  <div class="flex flex-col gap-5 pt-1">
    <!-- Hidden multi-file picker -->
    <input
      bind:this={fileInput}
      type="file"
      multiple
      accept={AUDIO_ACCEPT_ATTR}
      class="sr-only"
      aria-label="Choose audio files to upload"
      onchange={onFileInputChange}
    />

    <!-- Compact dashed dropzone -->
    <div
      role="region"
      aria-label="Audio file dropzone"
      ondragover={onDropzoneDragOver}
      ondragleave={onDropzoneDragLeave}
      ondrop={onDropzoneDrop}
      class="border-control-border bg-card mx-4 flex flex-col items-center gap-3 rounded-xl border border-dashed px-4 py-5 text-center transition-colors {isDragOver
        ? 'border-primary bg-primary/5'
        : ''}"
    >
      <div class="bg-muted text-primary flex size-10 items-center justify-center rounded-full">
        <FileAudio class="size-5" aria-hidden="true" />
      </div>
      <p class="text-muted-foreground text-sm">Drop FLAC, MP3, M4A, OGG, or WAV files here</p>
      <Button type="button" variant="secondary" size="sm" onclick={() => fileInput?.click()}>
        Browse files
      </Button>
    </div>

    <!-- Active upload batch file list -->
    {#if items.length > 0}
      <GroupedList.Section>
        {#each items as item (item.id)}
          <GroupedList.Row>
            <div class="flex min-w-0 flex-1 flex-col gap-2 py-0.5">
              <div class="flex items-center justify-between gap-4">
                <div class="min-w-0">
                  <div class="text-body text-foreground truncate md:text-sm">{item.name}</div>
                  <div class="text-muted-foreground text-xs tabular-nums">
                    {formatUploadBytes(item.size)}
                  </div>
                </div>

                {#if item.status === 'done'}
                  <div class="text-primary flex shrink-0 items-center gap-1.5 text-xs font-medium">
                    <CircleCheck class="size-4" aria-hidden="true" />
                    <span>Queued for scan</span>
                  </div>
                {:else if item.status === 'uploading'}
                  <span class="text-muted-foreground shrink-0 text-xs tabular-nums">
                    {item.progress}%
                  </span>
                {:else if item.status === 'waiting'}
                  <span class="text-muted-foreground shrink-0 text-xs">Waiting</span>
                {:else}
                  <div class="flex shrink-0 items-center gap-2">
                    <span
                      class="text-destructive-text max-w-44 truncate text-right text-xs"
                      title={item.errorMessage ?? undefined}
                    >
                      {item.errorMessage ?? 'Upload failed'}
                    </span>
                    {#if item.retryable}
                      <button
                        type="button"
                        onclick={() => retryItem(item.id)}
                        class="mh-target-min text-primary hover:text-foreground focus-ring inline-flex items-center gap-1 rounded-md px-1.5 text-xs font-medium"
                        aria-label={`Retry uploading ${item.name}`}
                      >
                        <RotateCw class="size-3.5" aria-hidden="true" />
                        <span>Retry</span>
                      </button>
                    {/if}
                  </div>
                {/if}
              </div>

              {#if item.status === 'uploading'}
                <LinearProgress value={item.progress} max={100} label={`Uploading ${item.name}`} />
              {/if}
            </div>
          </GroupedList.Row>
        {/each}
      </GroupedList.Section>
    {/if}

    <!-- Footer status and actions -->
    <div
      class="border-separator flex flex-wrap items-center justify-between gap-3 border-t px-4 pt-4"
    >
      <span role="status" class="text-muted-foreground text-xs">
        {summaryText}
      </span>
      <div class="flex shrink-0 items-center gap-2">
        {#if admin}
          <Button
            type="button"
            variant="ghost"
            size="sm"
            class="text-primary"
            onclick={openPipeline}
          >
            View in Pipeline
          </Button>
        {/if}
        <Button type="button" size="sm" onclick={closeDialog}>Done</Button>
      </div>
    </div>
  </div>
</BottomSheet.Root>

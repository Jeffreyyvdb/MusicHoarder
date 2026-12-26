<script lang="ts">
  import { Loader2, Upload } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { cn } from '#lib/utils.ts';
  import { COVER_ACCEPT_ATTR, validateCoverFile } from './metadata-edit-helpers.ts';

  type Props = {
    artist: string;
    title: string;
    coverUrl: string | null;
    disabled?: boolean;
    disabledMessage: string;
    uploading?: boolean;
    error?: string | null;
    onupload: (file: File) => Promise<void>;
  };

  let {
    artist,
    title,
    coverUrl,
    disabled = false,
    disabledMessage,
    uploading = $bindable(false),
    error = $bindable<string | null>(null),
    onupload
  }: Props = $props();

  let dragActive = $state(false);
  let fileInputEl = $state<HTMLInputElement | null>(null);

  async function handleFile(file: File | null | undefined) {
    if (!file || uploading || disabled) return;
    error = null;

    const validationError = validateCoverFile(file);
    if (validationError) {
      error = validationError;
      if (fileInputEl) fileInputEl.value = '';
      return;
    }

    uploading = true;
    try {
      await onupload(file);
    } catch (err) {
      error = err instanceof Error ? err.message : 'Could not upload cover image.';
    } finally {
      uploading = false;
      if (fileInputEl) fileInputEl.value = '';
    }
  }

  function onFileInputChange(event: Event) {
    const input = event.currentTarget as HTMLInputElement;
    void handleFile(input.files?.[0]);
  }

  function onDrop(event: DragEvent) {
    event.preventDefault();
    dragActive = false;
    if (disabled || uploading) return;
    void handleFile(event.dataTransfer?.files?.[0]);
  }

  function onDragOver(event: DragEvent) {
    event.preventDefault();
    if (!disabled && !uploading) dragActive = true;
  }

  function onDragLeave() {
    dragActive = false;
  }
</script>

<div class="flex items-start gap-4">
  <Cover
    {artist}
    {title}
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
      accept={COVER_ACCEPT_ATTR}
      class="sr-only"
      tabindex={-1}
      aria-hidden="true"
      onchange={onFileInputChange}
      disabled={uploading || disabled}
    />
    <Button
      type="button"
      variant="secondary"
      size="sm"
      busy={uploading}
      {disabled}
      onclick={() => fileInputEl?.click()}
      class="h-8 gap-1.5 rounded-lg px-3 text-xs font-medium"
    >
      {#if uploading}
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
        dragActive ? 'border-primary bg-primary/8' : 'border-control-border bg-muted'
      )}
    >
      <p class="text-muted-foreground text-nav-xs leading-snug">
        {#if disabled}
          {disabledMessage}
        {:else}
          Drop JPG, PNG, or WebP · max 10 MB
        {/if}
      </p>
    </div>
    {#if error}
      <p class="text-destructive-text text-xs" role="alert">{error}</p>
    {/if}
  </div>
</div>

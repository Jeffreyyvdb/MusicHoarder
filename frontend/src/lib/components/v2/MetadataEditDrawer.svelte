<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import { Dialog as DialogPrimitive } from 'bits-ui';
  import { Loader2, X } from '@lucide/svelte';
  import { holdAppInert } from '#lib/actions/inert-app.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { keepOpenForToasts } from '#lib/components/ui/sonner/keep-open.ts';
  import type { SegmentedTabpanelProps } from '#lib/components/ui/segmented-control/index.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    open?: boolean;
    title: string;
    subtitle?: string;
    dataSlot: string;
    subtitleDataSlot: string;
    nested?: boolean;
    saving: boolean;
    hasUnsavedChanges: boolean;
    saveBusy?: boolean;
    saveDisabled?: boolean;
    footerNote?: string;
    saveLabel?: string;
    panel?: SegmentedTabpanelProps;
    header?: Snippet;
    discardDescription: string;
    onsubmit: (event: SubmitEvent) => void | Promise<void>;
    onreset?: () => void;
    children: Snippet;
  };

  let {
    open = $bindable(false),
    title,
    subtitle,
    dataSlot,
    subtitleDataSlot,
    nested = false,
    saving,
    hasUnsavedChanges,
    saveBusy = saving,
    saveDisabled = false,
    footerNote,
    saveLabel = 'Save changes',
    panel,
    header,
    discardDescription,
    onsubmit,
    onreset,
    children
  }: Props = $props();

  const uid = $props.id();

  let formEl = $state<HTMLFormElement | null>(null);
  let confirmDiscardOpen = $state(false);
  let discardingChanges = false;
  let lastFocusedFormEl: HTMLElement | null = null;
  let wasOpen = false;

  $effect(() => (open ? holdAppInert() : undefined));

  $effect(() => {
    if (!open) {
      wasOpen = false;
      confirmDiscardOpen = false;
      discardingChanges = false;
      return;
    }
    if (wasOpen) return;
    wasOpen = true;
    confirmDiscardOpen = false;
    discardingChanges = false;
    lastFocusedFormEl = null;
    untrack(() => {
      onreset?.();
    });
  });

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
        : (formEl?.querySelector<HTMLElement>('input:not(:disabled), textarea:not(:disabled)') ??
          null);
    target?.focus();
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
      data-slot={dataSlot}
      data-elevated=""
      onInteractOutside={handleInteractOutside}
      onEscapeKeydown={handleEscapeKeydown}
      class={cn(
        'bg-popover text-popover-foreground border-separator data-open:animate-in data-closed:animate-out data-closed:fade-out-0 data-open:fade-in-0 fixed inset-x-0 bottom-0 flex max-h-[92svh] w-full flex-col rounded-t-2xl border-t shadow-[0_8px_24px_rgb(0_0_0/0.14)] duration-150 focus-visible:outline-hidden md:inset-y-0 md:right-0 md:left-auto md:max-h-none md:w-[420px] md:rounded-none md:border-t-0 md:border-l',
        nested ? 'z-[70]' : 'z-50',
        nested ? mediaAppearance() : undefined
      )}
    >
      <div class="border-separator shrink-0 border-b px-6 py-4">
        <div class="flex items-start justify-between gap-3">
          <div class="min-w-0">
            <DialogPrimitive.Title class="text-headline text-foreground font-semibold">
              {title}
            </DialogPrimitive.Title>
            {#if subtitle}
              <p class="text-muted-foreground mt-0.5 truncate text-xs" data-slot={subtitleDataSlot}>
                {subtitle}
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
        {@render header?.()}
      </div>

      <form
        bind:this={formEl}
        {...panel ?? { id: `${uid}-form` }}
        {onsubmit}
        onfocusin={handleFormFocusIn}
        class="flex min-h-0 flex-1 flex-col"
      >
        <div class="min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
          {@render children()}

          {#if footerNote}
            <p class="text-muted-foreground pt-1 text-xs">
              {footerNote}
            </p>
          {/if}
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
            busy={saveBusy}
            disabled={saveDisabled}
            class="gap-1.5 rounded-full px-5"
          >
            {#if saving}
              <Loader2 class="size-3.5 animate-spin" aria-hidden="true" />
            {/if}
            {saveLabel}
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
        {discardDescription}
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

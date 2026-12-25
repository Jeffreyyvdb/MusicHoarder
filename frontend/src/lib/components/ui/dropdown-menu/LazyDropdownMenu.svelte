<script lang="ts">
  import { tick, untrack, type Snippet } from 'svelte';
  import { createAttachmentKey } from 'svelte/attachments';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import { isNewBuildLive, reloadApp } from '#lib/app-update.ts';
  import {
    createLazyOverlayController,
    type LazyOverlayErrorInfo
  } from '#lib/components/lazy-overlay-controller.ts';
  import { prefetchOnIntent } from '#lib/lazy-views.ts';
  import { toastLoadFailure } from '#lib/load-failure-toast.ts';
  import {
    createLazyMenuFocusCoordinator,
    getCachedDropdownMenuModule,
    handleMenuTriggerKeyDown,
    isElementFocused,
    loadDropdownMenuModule,
    type DropdownMenuModule,
    type MenuFocusTarget
  } from './lazy-dropdown-menu.ts';

  export type VirtualAnchor = {
    getBoundingClientRect: () => DOMRect;
  };

  type Props = {
    /** Controlled or uncontrolled open state. */
    open?: boolean;
    /** Called whenever open state transitions. */
    onOpenChange?: (open: boolean) => void;
    /** Optional element ref forwarded to the active trigger (placeholder, error, or loaded). */
    triggerRef?: HTMLElement | null;
    /**
     * Trigger render snippet receiving `{ props }` to spread onto the button element.
     * Omit for programmatic point-anchored menus (renders an `sr-only` focus anchor once loaded).
     */
    trigger?: Snippet<[{ props: Record<string, unknown> }]>;
    /**
     * Menu content snippet receiving the dynamically loaded `DropdownMenu` module (and optional
     * virtual anchor when opened via `openAt`).
     */
    content: Snippet<[DropdownMenuModule, VirtualAnchor | null]>;
    /**
     * Optional inline error snippet rendered after retries are exhausted. Receives `retry`,
     * error metadata (including `isChunkError` and `reload`), and trigger props to spread onto the
     * retryable trigger button so `triggerRef`, ARIA attributes, and keyboard handling stay intact.
     */
    error?: Snippet<[() => void, LazyOverlayErrorInfo, Record<string, unknown>]>;
    /** Optional initial menu-item focus target when opened externally (e.g. from a resting button). */
    initialFocusTarget?: MenuFocusTarget | null;
    /** Maximum automatic retries for transient chunk load failures while online. */
    maxAutoRetries?: number;
    /** Base delay in ms before automatic retry. */
    retryDelayMs?: number;
    /** Optional callback invoked when chunk loading fails after retries are exhausted. */
    onError?: (err: unknown) => void;
    /** Toast message shown on exhausted chunk load failure. Pass `null` to suppress the toast. */
    errorMessage?: string | null;
    /** Optional loader override (primarily for unit tests). */
    load?: () => Promise<DropdownMenuModule>;
  };

  let {
    open = $bindable(false),
    onOpenChange,
    triggerRef = $bindable<HTMLElement | null>(null),
    trigger,
    content,
    error,
    initialFocusTarget = null,
    maxAutoRetries = 1,
    retryDelayMs = 400,
    onError,
    errorMessage = "Couldn't load that view. Check your connection and try again.",
    load = loadDropdownMenuModule
  }: Props = $props();

  let Loaded = $state.raw<DropdownMenuModule | null>(null);
  let updateReady = false;
  let failedError = $state<LazyOverlayErrorInfo | null>(null);
  let anchorPoint = $state<LongPressPoint | null>(null);

  const focusCoordinator = createLazyMenuFocusCoordinator();
  const triggerAttachmentKey = createAttachmentKey();

  function attachTriggerElement(node: HTMLElement) {
    triggerRef = node;
    return () => {
      if (triggerRef === node) {
        triggerRef = null;
      }
    };
  }

  const customAnchor = $derived.by<VirtualAnchor | null>(() => {
    const point = anchorPoint;
    if (!point) return null;
    return { getBoundingClientRect: () => new DOMRect(point.x, point.y, 0, 0) };
  });

  function setOpen(next: boolean) {
    if (next) {
      failedError = null;
      if (!Loaded && load === loadDropdownMenuModule) {
        const cached = getCachedDropdownMenuModule();
        if (cached) {
          Loaded = cached;
        }
      }
    } else {
      anchorPoint = null;
      focusCoordinator.setPendingFocusTarget(null);
    }
    open = next;
    onOpenChange?.(next);
  }

  function openWithTarget(target: MenuFocusTarget | null) {
    focusCoordinator.setPendingFocusTarget(target);
    setOpen(true);
  }

  function retry(target: MenuFocusTarget | null = null) {
    const hadFocus = isElementFocused(triggerRef);
    failedError = null;
    if (target) {
      focusCoordinator.setPendingFocusTarget(target);
    }
    setOpen(true);
    void focusCoordinator.restoreTriggerFocus(
      hadFocus,
      () => triggerRef,
      () => !Loaded,
      tick
    );
  }

  /** Programmatically open the menu anchored at a viewport coordinate (long-press / right-click). */
  export function openAt(point: LongPressPoint) {
    anchorPoint = point;
    focusCoordinator.setPendingFocusTarget(null);
    setOpen(true);
  }

  const controller = untrack(() =>
    createLazyOverlayController<DropdownMenuModule>({
      load: async () => ({ default: await load() }),
      maxAutoRetries,
      retryDelayMs,
      isNewBuildLive,
      onLoaded: (mod) => {
        const hadFocus = isElementFocused(triggerRef);
        failedError = null;
        Loaded = mod;
        void focusCoordinator.restoreTriggerFocus(
          hadFocus,
          () => triggerRef,
          () => !open,
          tick
        );
      },
      onStateChange: (state) => {
        updateReady = state.updateReady;
      },
      onExhaustedError: (err, isChunkError) => {
        const hadFocus = isElementFocused(triggerRef);
        failedError = {
          error: err,
          isChunkError,
          updateReady,
          reload: reloadApp
        };
        onError?.(err);
        if (errorMessage) toastLoadFailure(errorMessage, updateReady);
        setOpen(false);
        void focusCoordinator.restoreTriggerFocus(
          hadFocus,
          () => triggerRef,
          () => !open,
          tick
        );
      }
    })
  );

  $effect(() => {
    const isOpen = open;
    if (isOpen && initialFocusTarget && !focusCoordinator.getPendingFocusTarget()) {
      focusCoordinator.setPendingFocusTarget(initialFocusTarget);
    }
    if (isOpen && !Loaded && load === loadDropdownMenuModule) {
      const cached = getCachedDropdownMenuModule();
      if (cached) {
        Loaded = cached;
        return;
      }
    }
    if (!Loaded) {
      untrack(() => controller.setActive(isOpen));
    }
  });

  $effect(() => {
    if (!Loaded || !open) return;
    if (initialFocusTarget && !focusCoordinator.getPendingFocusTarget()) {
      focusCoordinator.setPendingFocusTarget(initialFocusTarget);
    }
    void focusCoordinator.flushMenuItemFocus(
      () => triggerRef,
      () => Boolean(Loaded && open),
      tick
    );
  });

  $effect(() => {
    const onOnline = () => controller.handleOnline();
    if (typeof window !== 'undefined') {
      window.addEventListener('online', onOnline);
    }
    return () => {
      if (typeof window !== 'undefined') {
        window.removeEventListener('online', onOnline);
      }
      controller.destroy();
    };
  });

  const placeholderTriggerProps = $derived<Record<string, unknown>>({
    'aria-haspopup': 'menu',
    'aria-expanded': open,
    ...prefetchOnIntent(load),
    [triggerAttachmentKey]: attachTriggerElement,
    onclick: (e: MouseEvent) => {
      if (e.defaultPrevented) return;
      openWithTarget(e.detail === 0 ? 'first' : null);
    },
    onkeydown: (e: KeyboardEvent) => {
      handleMenuTriggerKeyDown(e, {
        open,
        onOpen: (target) => openWithTarget(target),
        onCancel: () => setOpen(false)
      });
    }
  });

  const errorTriggerProps = $derived<Record<string, unknown>>({
    'aria-haspopup': 'menu',
    'aria-expanded': open,
    [triggerAttachmentKey]: attachTriggerElement,
    onclick: (e: MouseEvent) => {
      if (e.defaultPrevented) return;
      retry(e.detail === 0 ? 'first' : null);
    },
    onkeydown: (e: KeyboardEvent) => {
      handleMenuTriggerKeyDown(e, {
        open,
        onOpen: (target) => retry(target),
        onCancel: () => setOpen(false)
      });
    }
  });

  function withLoadedTriggerProps(props: Record<string, unknown>): Record<string, unknown> {
    const baseOnKeyDown = props.onkeydown as ((e: KeyboardEvent) => void) | undefined;
    return {
      ...props,
      onkeydown: (e: KeyboardEvent) => {
        if (e.defaultPrevented) return;
        if (e.key === 'ArrowUp') {
          e.preventDefault();
          openWithTarget('last');
          return;
        }
        baseOnKeyDown?.(e);
      }
    };
  }
</script>

{#if Loaded}
  <Loaded.Root bind:open={() => open, setOpen}>
    <Loaded.Trigger bind:ref={triggerRef}>
      {#snippet child({ props })}
        {#if trigger}
          {@render trigger({ props: withLoadedTriggerProps(props) })}
        {:else}
          <span {...props} tabindex="-1" aria-hidden="true" class="sr-only"></span>
        {/if}
      {/snippet}
    </Loaded.Trigger>
    {@render content(Loaded, customAnchor)}
  </Loaded.Root>
{:else if failedError && error}
  {@render error(() => retry(), failedError, errorTriggerProps)}
{:else if trigger}
  {@render trigger({ props: placeholderTriggerProps })}
{/if}

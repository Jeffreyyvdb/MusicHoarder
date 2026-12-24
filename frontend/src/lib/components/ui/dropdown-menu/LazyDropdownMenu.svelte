<script lang="ts">
  import { untrack, type Snippet } from 'svelte';
  import type { LongPressPoint } from '#lib/actions/long-press.ts';
  import { isNewBuildLive } from '#lib/app-update.ts';
  import { createLazyOverlayController } from '#lib/components/lazy-overlay-controller.ts';
  import { prefetchOnIntent } from '#lib/lazy-views.ts';
  import { toastLoadFailure } from '#lib/load-failure-toast.ts';
  import {
    getCachedDropdownMenuModule,
    loadDropdownMenuModule,
    type DropdownMenuModule
  } from './lazy-dropdown-menu.ts';

  export type VirtualAnchor = {
    getBoundingClientRect: () => DOMRect;
  };

  type Props = {
    /** Controlled or uncontrolled open state. */
    open?: boolean;
    /** Called whenever open state transitions. */
    onOpenChange?: (open: boolean) => void;
    /** Optional element ref forwarded to `DropdownMenu.Trigger`. */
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
    maxAutoRetries = 1,
    retryDelayMs = 400,
    onError,
    errorMessage = "Couldn't load that view. Check your connection and try again.",
    load = loadDropdownMenuModule
  }: Props = $props();

  let Loaded = $state.raw<DropdownMenuModule | null>(null);
  let updateReady = false;
  let anchorPoint = $state<LongPressPoint | null>(null);

  const customAnchor = $derived.by<VirtualAnchor | null>(() => {
    const point = anchorPoint;
    if (!point) return null;
    return { getBoundingClientRect: () => new DOMRect(point.x, point.y, 0, 0) };
  });

  function setOpen(next: boolean) {
    if (next && !Loaded && load === loadDropdownMenuModule) {
      const cached = getCachedDropdownMenuModule();
      if (cached) {
        Loaded = cached;
      }
    }
    open = next;
    if (!next) {
      anchorPoint = null;
    }
    onOpenChange?.(next);
  }

  /** Programmatically open the menu anchored at a viewport coordinate (long-press / right-click). */
  export function openAt(point: LongPressPoint) {
    anchorPoint = point;
    setOpen(true);
  }

  const controller = untrack(() =>
    createLazyOverlayController<DropdownMenuModule>({
      load: async () => ({ default: await load() }),
      maxAutoRetries,
      retryDelayMs,
      isNewBuildLive,
      onLoaded: (mod) => {
        Loaded = mod;
      },
      onStateChange: (state) => {
        updateReady = state.updateReady;
      },
      onExhaustedError: (err) => {
        onError?.(err);
        if (errorMessage) toastLoadFailure(errorMessage, updateReady);
        setOpen(false);
      }
    })
  );

  $effect(() => {
    const isOpen = open;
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
    onclick: (e: MouseEvent) => {
      if (e.defaultPrevented) return;
      setOpen(true);
    },
    onkeydown: (e: KeyboardEvent) => {
      if (e.defaultPrevented) return;
      if (e.key === 'ArrowDown') {
        e.preventDefault();
        setOpen(true);
      }
    }
  });
</script>

{#if Loaded}
  <Loaded.Root bind:open={() => open, setOpen}>
    <Loaded.Trigger bind:ref={triggerRef}>
      {#snippet child({ props })}
        {#if trigger}
          {@render trigger({ props })}
        {:else}
          <span {...props} tabindex="-1" aria-hidden="true" class="sr-only"></span>
        {/if}
      {/snippet}
    </Loaded.Trigger>
    {@render content(Loaded, customAnchor)}
  </Loaded.Root>
{:else if trigger}
  {@render trigger({ props: placeholderTriggerProps })}
{/if}

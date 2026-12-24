<script lang="ts">
  import { page } from '$app/state';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { canSetServer } from '#lib/native/shell.ts';
  import { inboxBadgeCount } from '#lib/stores/nav-badges.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import {
    loadAccountPanel,
    loadAccountSheet,
    prefetchOnIntent,
    prefetchViews
  } from '#lib/lazy-views.ts';
  import { cn } from '#lib/utils.ts';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { chromeGlass } from '#lib/glass/surfaces.ts';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { avatar } from '#lib/components/v2/AccountAvatar.svelte';

  // The account entry point — the App Store / Music pattern: an initials avatar that opens
  // everything about "you": the accounts this browser remembers, Appearance, Settings, the
  // admin's storage and folders, and Sign out. It replaces the sidebar's account card, the
  // top-bar theme toggle and the separate one-tap sign-out button.
  //
  // Compact (below md): a 32px avatar in a 44pt glass circle, like every other nav-bar item, that
  // presents a grouped bottom sheet. md+: a plain avatar in the desktop top bar that opens a menu
  // (no glass on desktop bars). Zero required props, so any bar can drop it in.
  type Props = { class?: string };
  const { class: className }: Props = $props();

  const user = $derived(page.data.user);
  const isMobile = new IsMobile();

  let open = $state(false);
  let triggerEl = $state<HTMLElement | null>(null);
  let serverDialogOpen = $state(false);
  let serverConfirmOpen = $state(false);

  // Storage and Change server hand off to a modal dialog. The panel's container closes first; its
  // close-auto-focus would otherwise pull focus back to this trigger, behind the dialog that is
  // now open, so skip it for that one close.
  let handingOff = false;
  function openStorage() {
    handingOff = true;
    open = false;
    storageUsage.dialogOpen = true;
  }
  function openChangeServer() {
    handingOff = true;
    open = false;
    if (canSetServer()) {
      serverDialogOpen = true;
    } else {
      serverConfirmOpen = true;
    }
  }
  function onCloseAutoFocus(event: Event) {
    if (!handingOff) return;
    handingOff = false;
    event.preventDefault();
  }
  function restoreTriggerFocus(event: Event) {
    if (!triggerEl?.isConnected) return;
    event.preventDefault();
    triggerEl.focus({ preventScroll: true });
  }

  const admin = $derived(isAdmin(user));
  const running = $derived(admin && pipelineOverlay.isAnyRunning);
  const inboxPending = $derived(inboxBadgeCount() ?? 0);

  const label = $derived.by(() => {
    const base = user ? `Account: ${user.displayName?.trim() || user.email}` : 'Account';
    const extras = [
      running ? 'pipeline running' : null,
      inboxPending > 0
        ? `${inboxPending > 99 ? 'more than 99' : inboxPending} items need review`
        : null
    ].filter((s) => s !== null);
    return extras.length ? `${base}, ${extras.join(', ')}` : base;
  });
  const name = $derived(user ? user.displayName?.trim() || user.email : '');
</script>

{#snippet accountPanel(presentation: 'sheet' | 'menu')}
  <LazyOverlay
    active={open}
    keepMounted={true}
    load={loadAccountPanel}
    onError={() => (open = false)}
  >
    {#snippet children(AccountPanelView)}
      <AccountPanelView
        {presentation}
        close={() => (open = false)}
        onstorage={openStorage}
        onchangeserver={openChangeServer}
      />
    {/snippet}
    {#snippet fallback()}
      <div
        role="status"
        aria-live="polite"
        class={presentation === 'sheet'
          ? 'text-muted-foreground text-subheadline flex min-h-40 items-center justify-center p-8'
          : 'text-muted-foreground flex min-h-24 items-center justify-center px-3 py-6 text-sm'}
      >
        Loading account…
      </div>
    {/snippet}
  </LazyOverlay>
{/snippet}

{#if user}
  {#if isMobile.current}
    <button
      bind:this={triggerEl}
      type="button"
      aria-label={label}
      aria-haspopup="dialog"
      aria-expanded={open}
      onclick={() => (open = true)}
      {...prefetchOnIntent(loadAccountSheet, loadAccountPanel)}
      class={cn(
        'rr-block mh-glass mh-chrome relative grid size-11 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
        'focus-visible:ring-ring transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] focus-visible:ring-2 active:scale-[0.94]',
        className
      )}
      {@attach glassSurface(chromeGlass)}
    >
      {@render avatar(name, user.email, 'size-8 text-nav')}
      {#if running}
        <span
          data-mh-account-status="running"
          class="bg-primary mh-v2-pulse ring-background absolute top-1 right-1 size-2.5 rounded-full ring-2"
          aria-hidden="true"
        ></span>
      {:else if inboxPending > 0}
        <span
          data-mh-account-status="inbox"
          class="bg-warning ring-background absolute top-1 right-1 size-2.5 rounded-full ring-2"
          aria-hidden="true"
        ></span>
      {/if}
    </button>
    <LazyOverlay active={open} load={loadAccountSheet} onError={() => (open = false)}>
      {#snippet children(AccountSheet)}
        <AccountSheet bind:open {onCloseAutoFocus}>
          {@render accountPanel('sheet')}
        </AccountSheet>
      {/snippet}
    </LazyOverlay>
  {:else}
    <LazyDropdownMenu bind:open bind:triggerRef={triggerEl}>
      {#snippet trigger({ props })}
        <button
          {...props}
          type="button"
          aria-label={label}
          onpointerenter={(e) => {
            (props.onpointerenter as ((ev: PointerEvent) => void) | undefined)?.(e);
            prefetchViews(loadAccountPanel);
          }}
          onfocus={(e) => {
            (props.onfocus as ((ev: FocusEvent) => void) | undefined)?.(e);
            prefetchViews(loadAccountPanel);
          }}
          class={cn(
            'rr-block grid size-8 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
            'focus-visible:ring-ring focus-visible:ring-2',
            className
          )}
        >
          {@render avatar(name, user.email, 'size-7 text-nav-xs')}
        </button>
      {/snippet}
      {#snippet content(DropdownMenu)}
        <DropdownMenu.Content align="end" class="w-72" {onCloseAutoFocus}>
          {@render accountPanel('menu')}
        </DropdownMenu.Content>
      {/snippet}
      {#snippet error(retry, info, props)}
        <div class={cn('inline-flex items-center gap-1.5', className)}>
          {#if info.isChunkError}
            <button
              type="button"
              onclick={info.reload}
              title="A newer version of MusicHoarder may be available"
              class="border-border bg-secondary text-secondary-foreground hover:bg-accent focus-visible:ring-ring inline-flex h-7 shrink-0 items-center rounded-full border px-2.5 text-xs font-medium focus-visible:ring-2 focus-visible:outline-hidden"
            >
              Reload app
            </button>
          {/if}
          <button
            {...props}
            type="button"
            aria-label={label}
            title={info.isChunkError
              ? 'Account menu failed to load — click to retry or reload the app'
              : 'Account menu failed to load — click to retry'}
            onclick={(e) => {
              if (e.defaultPrevented) return;
              if (typeof props.onclick === 'function') {
                (props.onclick as (ev: MouseEvent) => void)(e);
              } else {
                retry();
              }
            }}
            class="rr-block focus-visible:ring-ring grid size-8 shrink-0 place-items-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
          >
            {@render avatar(name, user.email, 'size-7 text-nav-xs')}
          </button>
        </div>
      {/snippet}
    </LazyDropdownMenu>
  {/if}

  <LazyOverlay
    active={serverDialogOpen || serverConfirmOpen}
    keepMounted={true}
    load={() => import('#lib/components/v2/ChangeServerDialogs.svelte')}
    onError={() => {
      serverDialogOpen = false;
      serverConfirmOpen = false;
    }}
  >
    {#snippet children(ChangeServerDialogsView)}
      <ChangeServerDialogsView
        bind:serverDialogOpen
        bind:serverConfirmOpen
        onCloseAutoFocus={restoreTriggerFocus}
      />
    {/snippet}
  </LazyOverlay>
{/if}

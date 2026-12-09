<script lang="ts">
  import { page } from '$app/state';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { inboxBadgeCount } from '#lib/stores/nav-badges.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { cn } from '#lib/utils.ts';
  import AccountPanel, { avatar } from '#lib/components/v2/AccountPanel.svelte';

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

  // Storage hands off to the breakdown dialog the shell mounts. The panel's container closes
  // first; its close-auto-focus would otherwise pull focus back to this trigger, behind the
  // dialog that is now open, so skip it for that one close.
  let handingOff = false;
  function openStorage() {
    handingOff = true;
    open = false;
    storageUsage.dialogOpen = true;
  }
  function onCloseAutoFocus(event: Event) {
    if (!handingOff) return;
    handingOff = false;
    event.preventDefault();
  }

  // The avatar carries what used to be the Inbox and Manage tabs' signals, for an admin only: a
  // green pulse while the pipeline runs, else an amber dot while the Inbox holds decisions.
  const admin = $derived(isAdmin(user));
  const running = $derived(admin && pipelineOverlay.isAnyRunning);
  const inboxPending = $derived(admin ? (inboxBadgeCount() ?? 0) : 0);
  const indicator = $derived<'running' | 'inbox' | null>(
    running ? 'running' : inboxPending > 0 ? 'inbox' : null
  );
  const status = $derived(
    indicator === 'running'
      ? ', pipeline running'
      : indicator === 'inbox'
        ? `, ${inboxPending} ${inboxPending === 1 ? 'item needs' : 'items need'} review`
        : ''
  );
  const label = $derived(
    user ? `Account: ${user.displayName?.trim() || user.email}${status}` : 'Account'
  );
  const name = $derived(user ? user.displayName?.trim() || user.email : '');
</script>

{#snippet dot(position: string)}
  {#if indicator}
    <span
      data-mh-account-dot={indicator}
      aria-hidden="true"
      class={cn(
        'ring-background absolute rounded-full ring-2',
        indicator === 'running' ? 'bg-primary mh-v2-pulse' : 'bg-amber-400',
        position
      )}
    ></span>
  {/if}
{/snippet}

{#if user}
  {#if isMobile.current}
    <button
      type="button"
      aria-label={label}
      aria-haspopup="dialog"
      aria-expanded={open}
      onclick={() => (open = true)}
      class={cn(
        'mh-glass mh-chrome grid size-11 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
        'focus-visible:ring-ring transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] focus-visible:ring-2 active:scale-[0.94]',
        className
      )}
    >
      <span class="relative grid place-items-center">
        {@render avatar(name, user.email, 'size-8 text-[13px]')}
        {@render dot('-top-0.5 -right-0.5 size-2.5')}
      </span>
    </button>
    <BottomSheet.Root bind:open title="Account" {onCloseAutoFocus}>
      {#snippet trailing()}
        <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
      {/snippet}
      <AccountPanel presentation="sheet" close={() => (open = false)} onstorage={openStorage} />
    </BottomSheet.Root>
  {:else}
    <DropdownMenu.Root bind:open>
      <DropdownMenu.Trigger
        aria-label={label}
        class={cn(
          'grid size-8 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
          'focus-visible:ring-ring focus-visible:ring-2',
          className
        )}
      >
        <span class="relative grid place-items-center">
          {@render avatar(name, user.email, 'size-7 text-[11px]')}
          {@render dot('-top-0.5 -right-0.5 size-2')}
        </span>
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="end" class="w-72" {onCloseAutoFocus}>
        <AccountPanel presentation="menu" close={() => (open = false)} onstorage={openStorage} />
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  {/if}
{/if}

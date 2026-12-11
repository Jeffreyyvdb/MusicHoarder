<script module lang="ts">
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  // Matches the native ShellServer rejection codes in mobile/www/index.html.
  export const SERVER_ERROR_MESSAGES: Record<string, string> = {
    invalid: 'Enter an address like music.example.com. It has to use https.',
    unreachable: 'Could not reach that address. Check it, and your connection.',
    not_musichoarder: 'That address does not answer as a MusicHoarder server.',
    local_network:
      'That server is on this network, and MusicHoarder was not allowed to reach devices on it. Allow Nearby devices for MusicHoarder in Settings, then try again.'
  };

  export function resolveServerErrorMessage(failure: unknown): string {
    const code =
      failure && typeof failure === 'object' && 'code' in failure
        ? String((failure as { code?: unknown }).code ?? '')
        : '';
    return SERVER_ERROR_MESSAGES[code] ?? SERVER_ERROR_MESSAGES.unreachable;
  }

  export function announceServerError(message: string): string {
    liveAnnouncer.announce(message, {
      politeness: 'assertive',
      channel: 'server-switcher-error'
    });
    return message;
  }
</script>

<script lang="ts">
  import { page } from '$app/state';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as Dialog from '#lib/components/ui/dialog/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { canSetServer, changeServer, setServer } from '#lib/native/shell.ts';
  import { inboxBadgeCount } from '#lib/stores/nav-badges.svelte.ts';
  import { pipelineOverlay } from '#lib/stores/pipeline-overlay.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { glassSurface } from '#lib/glass/glass.svelte.ts';
  import { chromeGlass } from '#lib/glass/surfaces.ts';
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
  let triggerEl = $state<HTMLElement | null>(null);
  let serverDialogOpen = $state(false);
  let serverConfirmOpen = $state(false);
  let serverAddress = $state('');
  let serverError = $state<string | null>(null);
  let serverSubmitting = $state(false);
  let serverAttempt = 0;

  const serverAddressId = $props.id();

  function isCurrentServer(raw: string): boolean {
    if (typeof location === 'undefined') return false;
    const text = raw.trim();
    if (!text) return false;
    try {
      if (!text.includes('://')) {
        return new URL(`https://${text}`).host.toLowerCase() === location.host.toLowerCase();
      }
      return new URL(text).origin.toLowerCase() === location.origin.toLowerCase();
    } catch {
      return false;
    }
  }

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
      serverAddress = typeof location === 'undefined' ? '' : location.host;
      serverError = null;
      serverSubmitting = false;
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

  function handleServerDialogOpenChange(next: boolean) {
    serverDialogOpen = next;
    if (!next) {
      serverAttempt += 1;
      serverSubmitting = false;
      serverError = null;
    }
  }

  async function submitServer(event: SubmitEvent) {
    event.preventDefault();
    if (serverSubmitting) return;
    const trimmed = serverAddress.trim();
    if (!trimmed) {
      serverError = announceServerError(SERVER_ERROR_MESSAGES.invalid);
      return;
    }
    if (isCurrentServer(trimmed)) {
      handleServerDialogOpenChange(false);
      return;
    }
    const attempt = ++serverAttempt;
    serverError = null;
    serverSubmitting = true;
    try {
      await setServer(trimmed);
    } catch (failure) {
      if (attempt !== serverAttempt || !serverDialogOpen) return;
      serverError = announceServerError(resolveServerErrorMessage(failure));
      serverSubmitting = false;
    }
  }

  const admin = $derived(isAdmin(user));
  const running = $derived(admin && pipelineOverlay.isAnyRunning);
  const inboxPending = $derived(admin ? (inboxBadgeCount() ?? 0) : 0);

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

{#if user}
  {#if isMobile.current}
    <button
      bind:this={triggerEl}
      type="button"
      aria-label={label}
      aria-haspopup="dialog"
      aria-expanded={open}
      onclick={() => (open = true)}
      class={cn(
        'mh-glass mh-chrome relative grid size-11 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
        'focus-visible:ring-ring transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] focus-visible:ring-2 active:scale-[0.94]',
        className
      )}
      {@attach glassSurface(chromeGlass)}
    >
      {@render avatar(name, user.email, 'size-8 text-[13px]')}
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
    <BottomSheet.Root bind:open title="Account" {onCloseAutoFocus}>
      {#snippet trailing()}
        <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
      {/snippet}
      <AccountPanel
        presentation="sheet"
        close={() => (open = false)}
        onstorage={openStorage}
        onchangeserver={openChangeServer}
      />
    </BottomSheet.Root>
  {:else}
    <DropdownMenu.Root bind:open>
      <DropdownMenu.Trigger
        bind:ref={triggerEl}
        aria-label={label}
        class={cn(
          'grid size-8 shrink-0 place-items-center rounded-full focus-visible:outline-hidden',
          'focus-visible:ring-ring focus-visible:ring-2',
          className
        )}
      >
        {@render avatar(name, user.email, 'size-7 text-[11px]')}
      </DropdownMenu.Trigger>
      <DropdownMenu.Content align="end" class="w-72" {onCloseAutoFocus}>
        <AccountPanel
          presentation="menu"
          close={() => (open = false)}
          onstorage={openStorage}
          onchangeserver={openChangeServer}
        />
      </DropdownMenu.Content>
    </DropdownMenu.Root>
  {/if}

  <Dialog.Root open={serverDialogOpen} onOpenChange={handleServerDialogOpenChange}>
    <Dialog.Content class="rounded-2xl p-6" onCloseAutoFocus={restoreTriggerFocus}>
      <Dialog.Header>
        <Dialog.Title class="text-title-3 pr-8">Change server</Dialog.Title>
        <Dialog.Description>
          Enter your MusicHoarder server address. Playback stops and widgets reset only after the
          new server connects.
        </Dialog.Description>
      </Dialog.Header>
      <form novalidate onsubmit={submitServer} class="flex flex-col gap-5">
        <div class="flex flex-col gap-1.5">
          <Label for={serverAddressId} class="text-muted-foreground text-xs">Server address</Label>
          <Input
            id={serverAddressId}
            type="url"
            inputmode="url"
            enterkeyhint="go"
            autocomplete="url"
            autocapitalize="off"
            autocorrect="off"
            spellcheck={false}
            placeholder="https://music.example.com"
            bind:value={serverAddress}
            oninput={() => (serverError = null)}
            aria-invalid={serverError ? 'true' : undefined}
            aria-describedby={serverError ? `${serverAddressId}-error` : undefined}
            busy={serverSubmitting}
          />
          {#if serverError}
            <p id="{serverAddressId}-error" class="text-destructive-text text-sm">
              {serverError}
            </p>
          {/if}
        </div>
        <Dialog.Footer class="mx-0 mb-0 grid grid-cols-2 gap-2 px-0 pb-0 md:flex md:flex-row">
          <Button
            type="button"
            variant="gray"
            size="pill"
            class="md:h-9 md:rounded-lg md:px-4 md:text-sm md:font-medium"
            onclick={() => handleServerDialogOpenChange(false)}
            busy={serverSubmitting}
          >
            Cancel
          </Button>
          <Button
            type="submit"
            size="pill"
            class="md:h-9 md:rounded-lg md:px-4 md:text-sm md:font-medium"
            busy={serverSubmitting}
          >
            {serverSubmitting ? 'Connecting…' : 'Connect'}
          </Button>
        </Dialog.Footer>
      </form>
    </Dialog.Content>
  </Dialog.Root>

  <AlertDialog.Root bind:open={serverConfirmOpen}>
    <AlertDialog.Content onCloseAutoFocus={restoreTriggerFocus}>
      <AlertDialog.Header>
        <AlertDialog.Title>Change server?</AlertDialog.Title>
        <AlertDialog.Description>
          This clears the saved server address, stops playback, and resets widgets until you connect
          to a server again.
        </AlertDialog.Description>
      </AlertDialog.Header>
      <AlertDialog.Footer>
        <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
        <AlertDialog.Action
          variant="destructive"
          onclick={() => {
            serverConfirmOpen = false;
            void changeServer();
          }}
        >
          Change server
        </AlertDialog.Action>
      </AlertDialog.Footer>
    </AlertDialog.Content>
  </AlertDialog.Root>
{/if}

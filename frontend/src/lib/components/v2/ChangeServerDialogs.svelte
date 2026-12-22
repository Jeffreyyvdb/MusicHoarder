<script module lang="ts">
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';

  // Matches the native ShellServer rejection codes in mobile/www/index.html.
  export const SERVER_ERROR_MESSAGES: Record<string, string> = {
    invalid:
      'Enter an address like music.example.com, or http://192.168.1.50:3000 on your local network.',
    public_http:
      'Public server addresses must use https. Plain http is only allowed on your local network.',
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
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as Dialog from '#lib/components/ui/dialog/index.ts';
  import { Input } from '#lib/components/ui/input/index.ts';
  import { Label } from '#lib/components/ui/label/index.ts';
  import { changeServer, setServer } from '#lib/native/shell.ts';

  type Props = {
    serverDialogOpen?: boolean;
    serverConfirmOpen?: boolean;
    onCloseAutoFocus?: (event: Event) => void;
  };

  let {
    serverDialogOpen = $bindable(false),
    serverConfirmOpen = $bindable(false),
    onCloseAutoFocus
  }: Props = $props();

  let serverAddress = $state(typeof location === 'undefined' ? '' : location.host);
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

  $effect(() => {
    if (serverDialogOpen) {
      serverAddress = typeof location === 'undefined' ? '' : location.host;
      serverError = null;
      serverSubmitting = false;
    }
  });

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
</script>

<Dialog.Root open={serverDialogOpen} onOpenChange={handleServerDialogOpenChange}>
  <Dialog.Content class="rounded-2xl p-6" {onCloseAutoFocus}>
    <Dialog.Header>
      <Dialog.Title class="text-title-3 pr-8">Change server</Dialog.Title>
      <Dialog.Description>
        Enter your MusicHoarder server address. Playback stops and widgets reset only after the new
        server connects.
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
  <AlertDialog.Content {onCloseAutoFocus}>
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

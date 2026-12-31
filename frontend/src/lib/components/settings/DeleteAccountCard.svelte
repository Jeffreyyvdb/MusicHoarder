<script lang="ts">
  import { toast } from 'svelte-sonner';
  import { Loader2 } from '@lucide/svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import ActionRow from '#lib/components/settings/ActionRow.svelte';
  import {
    fetchDeletionRequest,
    requestAccountDeletion,
    withdrawDeletionRequest,
    type DeletionRequestState
  } from '#lib/api-client.ts';
  import { formatDate } from '#lib/formatters.ts';
  import { captureFocusHandoff, type FocusHandoff } from '#lib/focus-handoff.ts';

  /**
   * Asking for this account to be deleted. App Store guideline 5.1.1(v) wants that to start inside
   * the app, without an email or a chat. An administrator carries out the deletion, so this is a
   * request that can be taken back until then.
   */
  type Props = {
    demo: boolean;
    userId: string;
    email: string;
  };
  const { demo, userId, email }: Props = $props();

  let request = $state<DeletionRequestState | null>(null);
  let failed = $state(false);
  let busy = $state(false);
  let confirmOpen = $state(false);
  let sectionEl = $state<HTMLElement | null>(null);
  let keepAccountRowRef = $state<HTMLElement | null>(null);
  let deleteAccountRowRef = $state<HTMLElement | null>(null);
  let suppressConfirmAutoFocus = false;

  function activeAlertDialog(): HTMLElement | null {
    if (typeof document === 'undefined') return null;
    return document.activeElement?.closest<HTMLElement>('[role="alertdialog"]') ?? null;
  }

  function handleConfirmCloseAutoFocus(e: Event) {
    if (!suppressConfirmAutoFocus) return;
    e.preventDefault();
    suppressConfirmAutoFocus = false;
  }

  async function load() {
    failed = false;
    try {
      request = await fetchDeletionRequest();
    } catch {
      failed = true;
    }
  }

  $effect(() => {
    if (!demo) void load();
  });

  async function change(
    action: () => Promise<DeletionRequestState>,
    done: string,
    error: string,
    existingHandoff?: FocusHandoff
  ) {
    if (busy) return;
    const handoff = existingHandoff ?? captureFocusHandoff([sectionEl, activeAlertDialog()]);
    busy = true;
    try {
      request = await action();
      toast.success(done);
      await handoff.moveAfterTick([
        () => keepAccountRowRef,
        () => deleteAccountRowRef,
        () => sectionEl?.querySelector<HTMLElement>('h2')
      ]);
    } catch (err) {
      toast.error(err instanceof Error ? err.message : error);
      if (existingHandoff) {
        await handoff.moveAfterTick([
          () => deleteAccountRowRef,
          () => keepAccountRowRef,
          () => sectionEl?.querySelector<HTMLElement>('h2')
        ]);
      }
    } finally {
      busy = false;
    }
  }
</script>

{#if demo}
  <GroupedList.Section
    headingLevel={2}
    header="Delete account"
    footer="Everyone who tries MusicHoarder shares this demo account, so it can’t be deleted from here. In your own account, Delete account is in this place."
  >
    <GroupedList.Row label="Not available in the demo" disabled />
  </GroupedList.Section>
{:else if failed}
  <GroupedList.Section headingLevel={2} header="Delete account">
    <LoadErrorState
      variant="row"
      grouped={false}
      title="Couldn’t check your account"
      retryLabel="Try again"
      onRetry={() => void load()}
    />
  </GroupedList.Section>
{:else if request === null}
  <GroupedList.Section headingLevel={2} header="Delete account">
    <GroupedList.Row label="Loading…">
      {#snippet trailing()}
        <Loader2 class="text-muted-foreground size-5 animate-spin" aria-hidden="true" />
      {/snippet}
    </GroupedList.Row>
  </GroupedList.Section>
{:else if request.requestedAtUtc}
  <GroupedList.Section
    bind:ref={sectionEl}
    headingLevel={2}
    header="Delete account"
    headerTabIndex={-1}
    footer={
      request.onlyAdmin
        ? 'You are now the only administrator who is staying, so your account can’t be deleted now: the server can’t run without one. Choose Keep my account to withdraw the request.'
        : `An administrator of this server deletes your account and its data within 30 days of your request, and emails ${email} when it is done. Until then your account works as before.`
    }
  >
    <GroupedList.Row
      label="Deletion requested"
      sublabel="Requested {formatDate(request.requestedAtUtc)}"
    />
    <ActionRow
      bind:ref={keepAccountRowRef}
      label="Keep my account"
      {busy}
      onclick={() =>
        void change(
          () => withdrawDeletionRequest(userId),
          'Your account stays. The request is withdrawn.',
          'Could not withdraw the request.'
        )
      }
    />
  </GroupedList.Section>
{:else if request.onlyAdmin}
  <GroupedList.Section
    bind:ref={sectionEl}
    headingLevel={2}
    header="Delete account"
    headerTabIndex={-1}
    footer="You are this server’s only administrator, and the server can’t run without one, so your account can’t be deleted here. To delete everything, delete the server’s database and files where it runs."
  >
    <GroupedList.Row label="Delete account" disabled />
  </GroupedList.Section>
{:else}
  <GroupedList.Section
    bind:ref={sectionEl}
    headingLevel={2}
    header="Delete account"
    headerTabIndex={-1}
  >
    <AlertDialog.Root
      bind:open={confirmOpen}
      onOpenChange={(open) => {
        if (open) suppressConfirmAutoFocus = false;
      }}
    >
      <AlertDialog.Trigger>
        {#snippet child({ props })}
          <GroupedList.Row
            bind:ref={deleteAccountRowRef}
            {...props}
            label="Delete account…"
            destructive
            {busy}
          />
        {/snippet}
      </AlertDialog.Trigger>
      <AlertDialog.Content class="rr-block" onCloseAutoFocus={handleConfirmCloseAutoFocus}>
        <AlertDialog.Header>
          <AlertDialog.Title>Delete your account?</AlertDialog.Title>
          <AlertDialog.Description>
            This asks an administrator to delete {email}, with your library, playlists, likes, play
            history, messages and share links. That happens within 30 days, and you get an email
            when it is finished. The music files stay on the server. You can change your mind until
            then, not after.
          </AlertDialog.Description>
        </AlertDialog.Header>
        <AlertDialog.Footer>
          <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
          <AlertDialog.Action
            variant="destructive"
            onclick={() => {
              suppressConfirmAutoFocus = true;
              const handoff = captureFocusHandoff([sectionEl, activeAlertDialog()]);
              confirmOpen = false;
              void change(
                () => requestAccountDeletion(userId),
                'Your account will be deleted within 30 days.',
                'Could not send the request.',
                handoff
              );
            }}
          >
            Request deletion
          </AlertDialog.Action>
        </AlertDialog.Footer>
      </AlertDialog.Content>
    </AlertDialog.Root>
  </GroupedList.Section>
{/if}

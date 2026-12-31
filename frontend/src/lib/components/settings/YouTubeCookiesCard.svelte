<script lang="ts">
  import { onMount } from 'svelte';
  import {
    CircleAlert,
    CircleCheck,
    FileUp,
    Loader2,
    RefreshCw,
    Trash2,
    Upload
  } from '@lucide/svelte';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { Textarea } from '#lib/components/ui/textarea/index.ts';
  import StatusLine from '#lib/components/settings/StatusLine.svelte';
  import { joinDescribedBy } from '#lib/components/settings/field-wiring.ts';
  import {
    checkYouTubeCookies,
    fetchYouTubeCookies,
    removeYouTubeCookies,
    replaceYouTubeCookies,
    type YouTubeCookieStatus
  } from '#lib/api-client.ts';
  import { formatRelativeTime } from '#lib/formatters.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    CookieFileError,
    describeExpiry,
    readCookieFile,
    summarizeCheck
  } from '#lib/youtube-cookies.ts';

  /**
   * The cookies yt-dlp uses to get past YouTube's bot check. They are an instance-wide credential,
   * so this section is admin-only (the parent renders it only for an admin) and the server never
   * sends a cookie value back: only whether they still sign in, who they sign in, and when they run out.
   */
  let status = $state<YouTubeCookieStatus | null>(null);
  let loadError = $state<string | null>(null);
  let checking = $state(false);
  let notice = $state<string | null>(null);
  let actionError = $state<string | null>(null);

  let sheetOpen = $state(false);
  let draft = $state('');
  let saving = $state(false);
  let sheetError = $state<string | null>(null);
  let dragging = $state(false);
  let fileInput = $state<HTMLInputElement | null>(null);

  let confirmingRemove = $state(false);

  onMount(() => {
    void fetchYouTubeCookies().then(
      (s) => (status = s),
      () => {
        loadError = 'Could not read the YouTube cookie status.';
        liveAnnouncer.announce(loadError, {
          politeness: 'assertive',
          channel: 'youtube-cookies-error'
        });
      }
    );
  });

  const account = $derived(summarizeCheck(status?.check ?? null));
  const expiry = $derived(
    status?.signInExpiresAtUtc ? describeExpiry(status.signInExpiresAtUtc) : null
  );

  async function checkAgain() {
    checking = true;
    notice = null;
    actionError = null;
    liveAnnouncer.announce('Checking YouTube cookies…', {
      politeness: 'polite',
      channel: 'youtube-cookies'
    });
    try {
      status = await checkYouTubeCookies();
      const summary = summarizeCheck(status?.check ?? null);
      liveAnnouncer.announce(`YouTube cookies checked: ${summary.value}.`, {
        politeness: summary.problem ? 'assertive' : 'polite',
        channel: 'youtube-cookies'
      });
    } catch {
      actionError = 'Could not check the cookies.';
      liveAnnouncer.announce(actionError, {
        politeness: 'assertive',
        channel: 'youtube-cookies-error'
      });
    } finally {
      checking = false;
    }
  }

  function openSheet() {
    draft = '';
    sheetError = null;
    dragging = false;
    sheetOpen = true;
  }

  async function takeFile(file: File | undefined) {
    if (!file) return;
    sheetError = null;
    try {
      draft = await readCookieFile(file);
    } catch (err) {
      sheetError = err instanceof CookieFileError ? err.message : `Could not read ${file.name}.`;
    }
  }

  async function save() {
    if (saving || draft.trim().length === 0) return;
    saving = true;
    sheetError = null;
    try {
      status = await replaceYouTubeCookies(draft);
      sheetOpen = false;
      draft = '';
      actionError = null;
      loadError = null;
      notice = 'Cookies saved. Downloads use them from now on.';
      liveAnnouncer.announce(notice, {
        politeness: 'polite',
        channel: 'youtube-cookies'
      });
    } catch (err) {
      sheetError = err instanceof Error ? err.message : 'Could not save the cookies.';
    } finally {
      saving = false;
    }
  }

  async function removeUploaded() {
    notice = null;
    actionError = null;
    try {
      status = await removeYouTubeCookies();
      notice = 'Uploaded cookies removed.';
      liveAnnouncer.announce(notice, {
        politeness: 'polite',
        channel: 'youtube-cookies'
      });
    } catch {
      actionError = 'Could not remove the cookies.';
      liveAnnouncer.announce(actionError, {
        politeness: 'assertive',
        channel: 'youtube-cookies-error'
      });
    }
  }
</script>

{#snippet footer()}
  <div class="flex flex-col gap-2">
    {#if loadError}
      <StatusLine tone="error" role={null}>{loadError}</StatusLine>
    {/if}
    {#if actionError}
      <StatusLine tone="error" role={null}>{actionError}</StatusLine>
    {/if}
    {#if notice}
      <StatusLine tone="success" role={null}>{notice}</StatusLine>
    {/if}
    <p>
      YouTube downloads need a signed-in session to get past YouTube’s bot check on a server. To get
      one: open a private or incognito window, sign in to YouTube, export the cookies for
      youtube.com with the “Get cookies.txt LOCALLY” extension, then close the window without
      signing out. YouTube rotates cookies in tabs that stay open, which would sign the export out.
    </p>
  </div>
{/snippet}

<GroupedList.Section headingLevel={2} header="YouTube" {footer}>
  {#if status}
    <GroupedList.Row label="Account" sublabel={account.sublabel} value={account.value}>
      {#snippet trailing()}
        {#if account.problem}
          <CircleAlert class="text-destructive-text size-5" aria-hidden="true" />
        {:else if status?.check?.state === 'signedIn'}
          <CircleCheck class="text-primary size-5" aria-hidden="true" />
        {/if}
      {/snippet}
    </GroupedList.Row>

    {#if status.hasSignIn}
      <GroupedList.Row
        label="Sign-in cookies expire"
        sublabel={expiry?.date}
        value={expiry?.relative ?? 'End of browser session'}
      />
    {/if}

    {#if status.source === 'uploaded' && status.uploadedAtUtc}
      <GroupedList.Row
        label="Updated"
        sublabel={
          status.refreshedAtUtc
            ? `Refreshed ${formatRelativeTime(status.refreshedAtUtc)}`
            : undefined
        }
        value={`Uploaded ${formatRelativeTime(status.uploadedAtUtc)}`}
      />
    {:else if status.source === 'file'}
      <GroupedList.Row
        label="Source"
        sublabel={
          status.fileModifiedAtUtc
            ? `File changed ${formatRelativeTime(status.fileModifiedAtUtc)}`
            : undefined
        }
        value="Server cookies file"
      />
    {:else}
      <GroupedList.Row
        label="Source"
        sublabel="Downloads run without a YouTube login."
        value="None"
      />
    {/if}
  {:else if !loadError}
    <GroupedList.Row label="Account" disabled>
      {#snippet trailing()}
        <Spinner class="text-muted-foreground" />
      {/snippet}
    </GroupedList.Row>
  {/if}

  <GroupedList.Row icon={Upload} onclick={openSheet}>
    <span class="text-body text-primary md:text-sm">Replace cookies…</span>
  </GroupedList.Row>
  {#if status && status.source !== 'none'}
    <GroupedList.Row icon={RefreshCw} onclick={checkAgain} busy={checking}>
      <span class="text-body text-primary md:text-sm">
        {checking ? 'Checking…' : 'Check again'}
      </span>
      {#snippet trailing()}
        {#if checking}
          <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
        {/if}
      {/snippet}
    </GroupedList.Row>
  {/if}
  {#if status?.source === 'uploaded'}
    <GroupedList.Row
      icon={Trash2}
      destructive
      label="Remove uploaded cookies"
      onclick={() => (confirmingRemove = true)}
    />
  {/if}
</GroupedList.Section>

<BottomSheet.Root
  bind:open={sheetOpen}
  title="YouTube cookies"
  description="Paste a cookies.txt export, or drop the file here."
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (sheetOpen = false)}>Cancel</BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={save} busy={saving} disabled={draft.trim().length === 0}>
      {#if saving}
        <Loader2 class="size-4 animate-spin" aria-hidden="true" />
      {/if}
      Save
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-3 px-4 pt-1 pb-4">
    <!-- A drop target for mice and trackpads; the button under it is the same thing for touch
         and keyboards. -->
    <div
      role="group"
      aria-label="Drop a cookies file"
      class="text-footnote text-muted-foreground flex flex-col items-center gap-2 rounded-xl border border-dashed px-4 py-5 text-center md:text-xs {dragging
        ? 'border-ring bg-secondary'
        : 'border-control-border'}"
      ondragover={(e) => {
        e.preventDefault();
        dragging = true;
      }}
      ondragleave={() => (dragging = false)}
      ondrop={(e) => {
        e.preventDefault();
        dragging = false;
        void takeFile(e.dataTransfer?.files[0]);
      }}
    >
      <FileUp class="size-5" aria-hidden="true" />
      <span>Drop a .txt or .json cookie export</span>
      <Button variant="secondary" class="pointer-coarse:h-11" onclick={() => fileInput?.click()}>
        Choose file…
      </Button>
      <input
        bind:this={fileInput}
        type="file"
        accept=".txt,.json,text/plain,application/json"
        class="sr-only"
        tabindex="-1"
        aria-hidden="true"
        onchange={(e) => {
          void takeFile(e.currentTarget.files?.[0]);
          e.currentTarget.value = '';
        }}
      />
    </div>

    <Textarea
      bind:value={draft}
      aria-label="Cookies"
      aria-invalid={sheetError ? true : undefined}
      aria-describedby={joinDescribedBy(
        sheetError ? 'youtube-cookies-error' : undefined,
        'youtube-cookies-hint'
      )}
      oninput={() => (sheetError = null)}
      placeholder="# Netscape HTTP Cookie File"
      rows={6}
      spellcheck="false"
      autocapitalize="off"
      autocomplete="off"
      class="font-mono"
    />

    {#if sheetError}
      <StatusLine id="youtube-cookies-error" tone="error">{sheetError}</StatusLine>
    {/if}
    <p id="youtube-cookies-hint" class="text-footnote text-muted-foreground md:text-xs">
      Only youtube.com and google.com cookies are kept. They are checked with YouTube before they
      replace the current ones, and stored encrypted.
    </p>
  </div>
</BottomSheet.Root>

<AlertDialog.Root bind:open={confirmingRemove}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>Remove the uploaded cookies?</AlertDialog.Title>
      <AlertDialog.Description>
        YouTube downloads will fall back to the server’s cookies file, or to no login when there is
        none. Downloads can then hit YouTube’s bot check again.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={() => void removeUploaded()}>
        Remove cookies
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

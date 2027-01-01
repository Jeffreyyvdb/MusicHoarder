<script lang="ts">
  import { FOCUSABLE_SELECTOR } from '#lib/actions/modal-contain.ts';
  import { page } from '$app/state';
  import { Link2, Send, UsersRound } from '@lucide/svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import ShareItemPreviewRow from './ShareItemPreviewRow.svelte';
  import { can, isAdmin } from '#lib/auth/capabilities.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { shareLink, type ShareLink } from '#lib/share-links.ts';
  import { sendTo } from '#lib/stores/send-to.svelte.ts';
  import { shareSheet, type ShareAlbumInfo } from '#lib/stores/share-sheet.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import {
    EXPIRATION_OPTIONS,
    createInitialSnapshot,
    createShareExpirationController,
    getExpiryStatus,
    getPublicLinkFooter,
    getPublicLinkSublabel,
    getSheetActionLabel,
    type ShareExpirationSnapshot
  } from './share-expiration.ts';

  type Props = {
    /** Optional pre-resolved link used by SSR tests and previews without triggering a network lookup. */
    initialLink?: ShareLink | null;
  };

  let { initialLink }: Props = $props();

  // One scoped Share sheet for the whole app (mounted lazily by the (app) layout).
  // Every sharing option states its audience and item scope before minting a link or grant:
  //   1. Public link (this song / full album) — anyone with the URL can stream and read lyrics
  //   2. Send in chat (this song / full album) — sends a playable link to MusicHoarder contacts
  //      (not in the iOS app, which has no Chats)
  //   3. Grant access to <album> — persistent Album-scope library grant for invited friends
  //
  // Opening the sheet only performs a read-only lookup (`findShareLink`) so tapping the public
  // link action preserves synchronous `navigator.share` user gesture activation without minting
  // links on open.

  const item = $derived(shareSheet.item);
  const isAlbum = $derived(item?.scope === 'album');
  const isPlaylist = $derived(item?.scope === 'playlist');
  const nested = $derived(item?.nested ?? false);
  const canShareWithPeople = $derived(
    isAdmin(page.data.user) && can(page.data.user, 'ManageOwnShares')
  );
  const albumTarget = $derived(canShareWithPeople ? (item?.album ?? null) : null);

  let controllerState = $state<ShareExpirationSnapshot | null>(null);
  const expiryState = $derived(controllerState ?? createInitialSnapshot(item, initialLink ?? null));
  const expiryController = createShareExpirationController({
    onChange: (next) => {
      controllerState = next;
    }
  });

  const hasExistingLink = $derived(expiryState.existingLink !== null);
  const expiryStatus = $derived(getExpiryStatus(expiryState));
  const publicLinkSublabel = $derived(getPublicLinkSublabel(expiryState));
  const publicLinkFooter = $derived(
    item ? getPublicLinkFooter(item.scope, hasExistingLink) : undefined
  );
  const actionLabel = $derived(getSheetActionLabel(hasExistingLink));

  $effect(() => {
    const current = item;
    if (!shareSheet.open || !current) {
      expiryController.reset();
      return;
    }
    void expiryController.load(current, initialLink);
    return () => {
      expiryController.reset();
    };
  });

  // Child ShareWithFriendDialog state (kept mounted once loaded, like SongDetailHost's overlays).
  let friendsTarget = $state<{
    album: ShareAlbumInfo;
    nested: boolean;
    opener: HTMLElement | null;
  } | null>(null);
  let friendsOpen = $state(false);
  let suppressCloseAutoFocus = false;

  function restoreFocus(opener: HTMLElement | null, isNested: boolean): boolean {
    if (opener?.isConnected) {
      opener.focus({ preventScroll: true });
      return true;
    }
    if (isNested && typeof document !== 'undefined') {
      const npDialog = document.querySelector<HTMLElement>('.mh-np');
      if (npDialog) {
        const moreBtn = npDialog.querySelector<HTMLElement>('button[aria-label="More"]');
        if (moreBtn && !moreBtn.hasAttribute('disabled')) {
          moreBtn.focus({ preventScroll: true });
          return true;
        }
        const first = npDialog.querySelector<HTMLElement>(FOCUSABLE_SELECTOR);
        if (first) {
          first.focus({ preventScroll: true });
          return true;
        }
        npDialog.focus({ preventScroll: true });
        return true;
      }
    }
    return false;
  }

  function makeChildCloseAutoFocus(opener: HTMLElement | null, isNested: boolean) {
    return (e: Event) => {
      if (restoreFocus(opener, isNested)) {
        e.preventDefault();
      }
    };
  }

  function handleCloseAutoFocus(e: Event) {
    if (suppressCloseAutoFocus) {
      e.preventDefault();
      suppressCloseAutoFocus = false;
      return;
    }
    if (restoreFocus(shareSheet.opener, nested)) {
      e.preventDefault();
    }
  }

  function handlePublicLink() {
    const current = item;
    if (!current) return;
    const { known, expiresAtUtc, clearExpiration } = expiryController.getPublicLinkOptions();
    // Call shareLink synchronously inside the click gesture so navigator.share keeps activation.
    shareLink({
      known,
      songId: current.songId,
      playlistId: current.playlistId,
      scope: current.scope,
      expiresAtUtc,
      clearExpiration
    });
    expiryController.reset();
    shareSheet.open = false;
  }

  function handleSendInChat() {
    const current = item;
    if (!current || current.scope === 'playlist' || current.songId == null) return;
    const opener = shareSheet.opener;
    const isNested = current.nested ?? false;
    suppressCloseAutoFocus = true;
    shareSheet.open = false;
    sendTo.show({
      songId: current.songId,
      scope: current.scope,
      title: current.title,
      subtitle: current.subtitle ?? null,
      coverUrl: current.coverUrl ?? null,
      nested: isNested,
      onCloseAutoFocus: makeChildCloseAutoFocus(opener, isNested)
    });
  }

  function handleGrantAlbumAccess() {
    const current = item;
    const album = albumTarget;
    if (!current || !album) return;
    const opener = shareSheet.opener;
    const isNested = current.nested ?? false;
    suppressCloseAutoFocus = true;
    shareSheet.open = false;
    friendsTarget = { album, nested: isNested, opener };
    friendsOpen = true;
  }
</script>

<BottomSheet.Root
  bind:open={shareSheet.open}
  {nested}
  class={nested ? mediaAppearance() : undefined}
  title="Share"
  onCloseAutoFocus={handleCloseAutoFocus}
>
  {#snippet trailing()}
    <BottomSheet.Action prominent={hasExistingLink} onclick={() => (shareSheet.open = false)}>
      {actionLabel}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-5 pb-6 md:px-4">
    {#if item}
      <GroupedList.Section>
        <ShareItemPreviewRow {item} />
      </GroupedList.Section>

      <GroupedList.Section header="Public link" footer={publicLinkFooter}>
        <GroupedList.Row label="Link expires" class="py-3">
          {#if expiryStatus}
            <span
              role={expiryStatus.tone === 'error' ? 'alert' : 'status'}
              class={[
                'text-subheadline break-words md:text-xs',
                expiryStatus.tone === 'saved'
                  ? 'text-primary'
                  : expiryStatus.tone === 'error'
                    ? 'text-destructive-text'
                    : 'text-muted-foreground'
              ]}
            >
              {expiryStatus.text}
            </span>
          {/if}
          <SegmentedControl
            class="mt-2.5 w-full [&>button]:px-1"
            label="Link expiration"
            role="radiogroup"
            items={EXPIRATION_OPTIONS}
            value={expiryState.selectedPreset}
            onValueChange={(next) => {
              void expiryController.selectPreset(next);
            }}
          />
        </GroupedList.Row>
        <GroupedList.Row
          icon={Link2}
          label={
            isPlaylist
              ? 'Public link (live playlist)'
              : isAlbum
                ? 'Public link (full album)'
                : 'Public link (this song)'
          }
          sublabel={publicLinkSublabel}
          onclick={handlePublicLink}
        />
      </GroupedList.Section>

      {#if offersChats() && !isPlaylist}
        <GroupedList.Section
          header="Direct chat"
          footer={
            isAlbum
              ? 'Sends a playable link for the full album to selected MusicHoarder contacts in direct chat.'
              : 'Sends a playable link for this song to selected MusicHoarder contacts in direct chat.'
          }
        >
          <GroupedList.Row
            icon={Send}
            label={isAlbum ? 'Send in chat (full album)' : 'Send in chat (this song)'}
            sublabel="MusicHoarder contacts in direct chat"
            chevron
            onclick={handleSendInChat}
          />
        </GroupedList.Section>
      {/if}

      {#if albumTarget}
        <GroupedList.Section
          header="Library access"
          footer={`Grants invited friends access to the full album “${albumTarget.title}” inside their own library.`}
        >
          <GroupedList.Row
            icon={UsersRound}
            label={`Grant access to ${albumTarget.title}`}
            sublabel="Invited friends · full album in their library"
            chevron
            onclick={handleGrantAlbumAccess}
          />
        </GroupedList.Section>
      {/if}
    {/if}
  </div>
</BottomSheet.Root>

{#if friendsTarget}
  {@const target = friendsTarget}
  <LazyOverlay
    active={friendsOpen}
    load={() => import('#lib/components/file-browser/ShareWithFriendDialog.svelte')}
    keepMounted={true}
    onError={() => (friendsOpen = false)}
  >
    {#snippet children(ShareWithFriendDialogView)}
      <ShareWithFriendDialogView
        bind:open={friendsOpen}
        nested={target.nested}
        artist={target.album.artist}
        album={target.album.title}
        onnavigate={target.nested ? () => songDetail.close() : undefined}
        onCloseAutoFocus={makeChildCloseAutoFocus(target.opener, target.nested)}
      />
    {/snippet}
  </LazyOverlay>
{/if}

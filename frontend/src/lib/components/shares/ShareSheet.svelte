<script lang="ts">
  import { page } from '$app/state';
  import { Disc3, Link2, ListMusic, Music, Send, UsersRound } from '@lucide/svelte';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { SegmentedControl } from '#lib/components/ui/segmented-control/index.ts';
  import { can, isAdmin } from '#lib/auth/capabilities.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { findShareLink, shareLink, type ShareLink } from '#lib/share-links.ts';
  import { sendTo } from '#lib/stores/send-to.svelte.ts';
  import { shareSheet, type ShareAlbumInfo } from '#lib/stores/share-sheet.svelte.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';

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

  type ExpirationPreset = 'never' | '24h' | '7d' | '30d';
  const EXPIRATION_OPTIONS: { value: ExpirationPreset; label: string; ms: number | null }[] = [
    { value: 'never', label: 'Never', ms: null },
    { value: '24h', label: '24h', ms: 24 * 60 * 60 * 1000 },
    { value: '7d', label: '7 days', ms: 7 * 24 * 60 * 60 * 1000 },
    { value: '30d', label: '30 days', ms: 30 * 24 * 60 * 60 * 1000 }
  ];

  let expiration = $state<ExpirationPreset>('never');
  let expirationTouched = $state(false);
  let prefetched = $state<{ key: string; link: ShareLink | null } | null>(null);
  const targetKey = $derived(
    item ? `${item.scope}:${item.scope === 'playlist' ? item.playlistId : item.songId}` : null
  );

  $effect(() => {
    const current = item;
    const key = targetKey;
    expiration = 'never';
    expirationTouched = false;
    if (!shareSheet.open || !current || !key) {
      prefetched = null;
      return;
    }
    let cancelled = false;
    void findShareLink(current.lookupSongIds, current.scope).then((link) => {
      if (!cancelled) prefetched = { key, link };
    });
    return () => {
      cancelled = true;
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

  const FOCUSABLE = ['button', '[href]', 'input', 'select', 'textarea', '[tabindex]']
    .map((tag) => `${tag}:not([disabled]):not([tabindex="-1"])`)
    .join(', ');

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
        const first = npDialog.querySelector<HTMLElement>(FOCUSABLE);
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
    const known = prefetched?.key === targetKey ? prefetched.link : null;
    const preset = EXPIRATION_OPTIONS.find((opt) => opt.value === expiration);
    const expiresAtUtc =
      preset?.ms != null ? new Date(Date.now() + preset.ms).toISOString() : undefined;
    const clearExpiration = expirationTouched && expiration === 'never' ? true : undefined;
    // Call shareLink synchronously inside the click gesture so navigator.share keeps activation.
    shareLink({
      known,
      songId: current.songId,
      playlistId: current.playlistId,
      scope: current.scope,
      expiresAtUtc,
      clearExpiration
    });
    prefetched = null;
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
    <BottomSheet.Action prominent onclick={() => (shareSheet.open = false)}>
      Done
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-5 pb-6 md:px-4">
    {#if item}
      <GroupedList.Section>
        <GroupedList.Row
          label={item.title}
          sublabel={[isPlaylist ? 'Playlist' : isAlbum ? 'Album' : 'Song', item.subtitle]
            .filter(Boolean)
            .join(' · ')}
        >
          {#snippet leading()}
            {#if item.coverUrl}
              <Cover
                artist={item.subtitle ?? ''}
                title={item.title}
                coverUrl={item.coverUrl}
                size={44}
                corner={6}
                dprCap={3}
              />
            {:else}
              <span
                class="bg-muted text-muted-foreground grid size-11 place-items-center rounded-md"
              >
                {#if isPlaylist}<ListMusic
                    class="size-5"
                    aria-hidden="true"
                  />{:else if isAlbum}<Disc3 class="size-5" aria-hidden="true" />{:else}<Music
                    class="size-5"
                    aria-hidden="true"
                  />{/if}
              </span>
            {/if}
          {/snippet}
        </GroupedList.Row>
      </GroupedList.Section>

      <GroupedList.Section
        header="Public link"
        footer={isPlaylist
          ? 'Creates a public web link for this live playlist. Anyone with the URL can stream your tracks in playlist order and read lyrics.'
          : isAlbum
            ? 'Creates a public web link for the full album. Anyone with the URL can stream it and read lyrics.'
            : 'Creates a public web link for this song only. Anyone with the URL can stream it and read lyrics.'}
      >
        <GroupedList.Row
          icon={Link2}
          label={isPlaylist
            ? 'Public link (live playlist)'
            : isAlbum
              ? 'Public link (full album)'
              : 'Public link (this song)'}
          sublabel="Anyone with the URL can stream and read lyrics"
          onclick={handlePublicLink}
        />
        <GroupedList.Row label="Link expires">
          {#snippet trailing()}
            <SegmentedControl
              label="Link expiration"
              role="radiogroup"
              items={EXPIRATION_OPTIONS}
              value={expiration}
              onValueChange={(next) => {
                expiration = next;
                expirationTouched = true;
              }}
            />
          {/snippet}
        </GroupedList.Row>
      </GroupedList.Section>

      {#if offersChats() && !isPlaylist}
        <GroupedList.Section
          header="Direct chat"
          footer={isAlbum
            ? 'Sends a playable link for the full album to selected MusicHoarder contacts in direct chat.'
            : 'Sends a playable link for this song to selected MusicHoarder contacts in direct chat.'}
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

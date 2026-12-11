<script lang="ts">
  import { Loader2, UserRoundPlus } from '@lucide/svelte';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { toast } from 'svelte-sonner';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SheetStatusNotice } from '#lib/components/ui/sheet-status-notice/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { createAsyncResource } from '#lib/async-resource.svelte.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    createFriendGrant,
    listFriends,
    revokeFriendGrant,
    type FriendView
  } from '#lib/api-client.ts';

  /**
   * Per-album friend sharing: each friend row is a toggle for "can this person see this album".
   * Ticking creates an Album-scope grant, unticking revokes it. Friends who already hold an
   * Entire-library grant show as covered and can't be unticked here (that lives in Settings →
   * People, where the wider grant is managed).
   */
  let {
    open = $bindable(false),
    artist,
    album,
    nested = false,
    onnavigate
  }: {
    open?: boolean;
    artist: string;
    album: string;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
    /** A link to Settings → People was followed; Now Playing closes so the page shows. */
    onnavigate?: () => void;
  } = $props();

  // The links lead to another page: the sheet (and whatever it was opened over) gets out of the way.
  function leave() {
    open = false;
    onnavigate?.();
  }

  const friendsResource = createAsyncResource(
    async () => (await listFriends()).filter((f) => !f.isDisabled),
    { fallbackError: 'Could not load your friends.' }
  );
  const friends = $derived(friendsResource.data ?? []);
  let busyId = $state<string | null>(null);

  $effect(() => {
    if (!open) {
      friendsResource.reset();
      busyId = null;
      return;
    }
    void friendsResource.load();
    return () => {
      friendsResource.cancel();
    };
  });

  function albumGrantOf(friend: FriendView) {
    return friend.grants.find(
      (g) =>
        g.scope === 'Album' &&
        (g.artist ?? '').toLowerCase() === artist.toLowerCase() &&
        (g.album ?? '').toLowerCase() === album.toLowerCase()
    );
  }

  function artistGrantOf(friend: FriendView) {
    return friend.grants.find(
      (g) => g.scope === 'Artist' && (g.artist ?? '').toLowerCase() === artist.toLowerCase()
    );
  }

  function hasLibraryGrant(friend: FriendView) {
    return friend.grants.some((g) => g.scope === 'Library');
  }

  let announcedEmpty = false;
  $effect(() => {
    const isEmpty =
      open &&
      !friendsResource.isError &&
      !friendsResource.isRetrying &&
      !friendsResource.isLoading &&
      !friendsResource.isIdle &&
      friends.length === 0;
    if (isEmpty && !announcedEmpty) {
      liveAnnouncer.announce("You haven't invited anyone yet.", {
        politeness: 'polite',
        channel: 'share-friends-empty'
      });
    }
    announcedEmpty = isEmpty;
  });

  async function toggle(friend: FriendView) {
    if (busyId) return;
    const friendLabel = friend.displayName ?? friend.email;
    const existing = albumGrantOf(friend);
    busyId = friend.id;
    liveAnnouncer.announce(
      existing
        ? `Removing ${album} share for ${friendLabel}…`
        : `Sharing ${album} with ${friendLabel}…`,
      { politeness: 'polite', channel: 'share-friends-save' }
    );
    try {
      if (existing) {
        await revokeFriendGrant(friend.id, existing.id);
      } else {
        await createFriendGrant(friend.id, { scope: 'album', artist, album });
      }
      friendsResource.setData((await listFriends()).filter((f) => !f.isDisabled));
      liveAnnouncer.announce(
        existing
          ? `Stopped sharing ${album} with ${friendLabel}.`
          : `Shared ${album} with ${friendLabel}.`,
        { politeness: 'polite', channel: 'share-friends-save' }
      );
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Could not update that share.';
      liveAnnouncer.announce(message, {
        politeness: 'assertive',
        channel: 'share-friends-save-error'
      });
      toast.error(message);
    } finally {
      busyId = null;
    }
  }
</script>

<!-- A sheet on a phone, a dialog on desktop: one switch row per invited account, so the whole
     44pt row is the control's label rather than a 16px checkbox. -->
<BottomSheet.Root
  bind:open
  {nested}
  class={nested ? mediaAppearance() : undefined}
  title="Share with a friend"
  description="Pick who can see and stream {album} by {artist}. It shows up in their library, marked as shared by you."
>
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={() => (open = false)}>Done</BottomSheet.Action>
  {/snippet}

  {#if friendsResource.isError || friendsResource.isRetrying}
    <LoadErrorState
      variant="row"
      title="Couldn't load your friends"
      detail="MusicHoarder couldn't reach the server. Try again in a moment."
      retrying={friendsResource.isRetrying}
      announceChannel="share-friends-error"
      onRetry={() => void friendsResource.retry()}
    />
  {:else if friendsResource.isLoading || friendsResource.isIdle}
    <SheetStatusNotice
      kind="loading"
      message="Loading friends…"
      srOnlyMessage
      spinnerClass="size-5"
      announce={open}
      announceChannel="share-friends-loading"
      class="py-8"
    />
  {:else if friends.length === 0}
    <div class="flex flex-col items-center gap-3 px-4 py-6 text-center">
      <p role="status" aria-live="off" class="text-body text-muted-foreground md:text-sm">
        You haven't invited anyone yet.
      </p>
      <Button
        variant="gray"
        size="pill"
        href="/settings?tab=people"
        onclick={leave}
        class="text-primary md:h-8 md:text-sm"
      >
        <UserRoundPlus />
        Invite someone
      </Button>
    </div>
  {:else}
    {#snippet peopleFooter()}
      Sharing a whole artist or your entire library is managed in
      <a
        href="/settings?tab=people"
        onclick={leave}
        class="text-primary underline-offset-2 hover:underline">Settings → People</a
      >.
    {/snippet}
    <GroupedList.Section header="People" footer={peopleFooter}>
      {#each friends as friend (friend.id)}
        {@const covered = hasLibraryGrant(friend)}
        {@const viaArtist = !covered && Boolean(artistGrantOf(friend))}
        {@const shared = Boolean(albumGrantOf(friend))}
        <GroupedList.Row
          label={friend.displayName ?? friend.email}
          sublabel={covered
            ? 'Already has your entire library'
            : viaArtist
              ? 'Already has this artist'
              : undefined}
        >
          {#snippet trailing()}
            <span class="flex items-center gap-2">
              {#if busyId === friend.id}
                <Loader2 class="text-muted-foreground size-4 animate-spin" aria-hidden="true" />
                <span class="sr-only">Saving</span>
              {/if}
              <Switch
                checked={covered || viaArtist || shared}
                disabled={covered || viaArtist}
                aria-disabled={busyId !== null || undefined}
                aria-busy={busyId === friend.id || undefined}
                aria-label={`Share ${album} with ${friend.displayName ?? friend.email}`}
                onCheckedChange={() => toggle(friend)}
              />
            </span>
          {/snippet}
        </GroupedList.Row>
      {/each}
    </GroupedList.Section>
  {/if}
</BottomSheet.Root>

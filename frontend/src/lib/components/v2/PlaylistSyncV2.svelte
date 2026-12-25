<script lang="ts">
  import { LinearProgress } from '#lib/components/ui/progress/index.ts';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import {
    Heart,
    ListVideo,
    FileAudio,
    Loader2,
    Music2,
    AlertCircle,
    CircleCheck,
    RefreshCw,
    X
  } from '@lucide/svelte';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import {
    fetchPlaylistCollections,
    subscribePlaylist,
    unsubscribePlaylist,
    regenerateExportedPlaylists,
    type PlaylistCollection
  } from '#lib/api-client.ts';
  import { toast } from 'svelte-sonner';
  import { captureBannerDismissHandoff } from '#lib/focus-handoff.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { SPOTIFY_LOGIN_ENDED } from '#lib/spotify-login.ts';
  import { cn } from '#lib/utils.ts';
  import {
    collectionKey,
    collectionSubtitle,
    createPlaylistExportPoller,
    dedupeCollections,
    upsertCollectionSorted,
    type PlaylistSyncBanner
  } from '#lib/components/v2/playlist-sync-state.ts';

  const isMobile = new IsMobile();
  const compact = $derived(isMobile.current);

  let collections = $state<PlaylistCollection[]>([]);
  let spotifyConnected = $state(true);
  let spotifyReconnectNeeded = $state(false);
  let spotifyError = $state<string | null>(null);
  let loading = $state(true);
  let refreshing = $state(false);
  let error = $state<string | null>(null);
  let regenerating = $state(false);
  let banner = $state<PlaylistSyncBanner | null>(null);
  let bannerEl = $state<HTMLElement | null>(null);
  let busyKeys = $state(new Set<string>());

  function dismissBanner() {
    const scrollerRoot = bannerEl?.parentElement ?? null;
    const handoff = captureBannerDismissHandoff({
      containers: bannerEl,
      fallbacks: [
        () => scrollerRoot?.querySelector<HTMLElement>('h1[tabindex="-1"], h2[tabindex="-1"]'),
        () => scrollerRoot?.querySelector<HTMLElement>('button:not([disabled]), a[href]')
      ]
    });
    banner = null;
    void handoff.complete();
  }

  function setBusy(key: string, on: boolean) {
    const next = new Set(busyKeys);
    if (on) next.add(key);
    else next.delete(key);
    busyKeys = next;
  }

  function setBanner(next: PlaylistSyncBanner | null) {
    banner = next;
    if (!next) return;
    liveAnnouncer.announce(next.message, {
      politeness: next.type === 'error' ? 'assertive' : 'polite',
      channel: 'playlist-sync-banner'
    });
  }

  const exportPoller = createPlaylistExportPoller({
    tick: () => load(true),
    getCollections: () => collections,
    isSpotifyConnected: () => spotifyConnected,
    onComplete: (mode) => {
      setBanner({
        type: 'success',
        message:
          mode === 'regenerate'
            ? 'Synced playlist files finished regenerating.'
            : 'Playlist file finished generating.'
      });
    },
    onTimeout: () => {
      setBanner({
        type: 'success',
        message:
          'Playlist export is still running in the background — click Refresh later to check status.',
        retryable: true
      });
    },
    onDisconnected: () => {
      setBanner({
        type: 'success',
        message: 'Spotify is disconnected — synced playlists will export once it is reconnected.'
      });
    }
  });

  async function load(quiet = false): Promise<boolean> {
    if (!quiet) loading = true;
    error = null;
    try {
      const result = await fetchPlaylistCollections();
      // Dedupe by key as a safety net — the keyed {#each} below throws on a duplicate key, so never
      // let two collections with the same (kind, playlistId) reach the render.
      collections = dedupeCollections(result.collections);
      spotifyConnected = result.spotifyConnected;
      spotifyReconnectNeeded = result.spotifyReconnectNeeded;
      const prevSpotifyError = spotifyError;
      spotifyError = result.spotifyError ?? null;
      if (spotifyError && spotifyError !== prevSpotifyError) {
        liveAnnouncer.announce(spotifyError, {
          politeness: 'assertive',
          channel: 'playlist-sync-spotify-error'
        });
      }
      return true;
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Failed to load playlists';
      if (!quiet) {
        error = message;
      } else {
        exportPoller.stop();
        setBanner({
          type: 'error',
          message: `Couldn’t refresh playlist status: ${message}. Click Refresh to try again.`,
          retryable: true
        });
      }
      return false;
    } finally {
      if (!quiet) loading = false;
    }
  }

  async function onRefresh() {
    if (loading || refreshing) return;
    if (error && collections.length === 0) {
      await load(false);
      return;
    }
    refreshing = true;
    try {
      const ok = await load(true);
      if (ok) {
        if (exportPoller.isPolling()) {
          exportPoller.evaluate(collections, spotifyConnected);
        } else if (banner?.type === 'error') {
          setBanner(null);
        }
      }
    } finally {
      refreshing = false;
    }
  }

  $effect(() => {
    void load();
    return () => {
      exportPoller.destroy();
    };
  });

  async function onSubscribe(c: PlaylistCollection) {
    const key = collectionKey(c);
    setBusy(key, true);
    setBanner(null);
    try {
      const res = await subscribePlaylist({
        kind: c.kind,
        spotifyPlaylistId: c.spotifyPlaylistId,
        name: c.name
      });
      // Optimistic: flip to subscribed (with the new row id so Remove works at once) and ensure
      // the row is present in sorted order (Undo after a disconnected unsubscribe re-inserts it).
      const restored: PlaylistCollection = {
        ...c,
        subscribed: true,
        id: res.id,
        lastGeneratedAtUtc: null
      };
      collections = upsertCollectionSorted(collections, restored);
      if (!spotifyConnected) {
        setBanner({
          type: 'success',
          message: `Syncing “${c.name}” — it will export once Spotify is reconnected.`
        });
      } else {
        setBanner({
          type: 'success',
          message: `Syncing “${c.name}” — generating its playlist file in the background. Refreshing…`
        });
        exportPoller.start({
          targetKeys: [key],
          requestedAtUtc: res.requestedAtUtc,
          mode: 'subscribe',
          existingCollections: collections
        });
      }
    } catch (err) {
      setBanner({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to add playlist'
      });
    } finally {
      setBusy(key, false);
    }
  }

  async function onUnsubscribe(c: PlaylistCollection) {
    if (c.id == null) return;
    const key = collectionKey(c);
    setBusy(key, true);
    setBanner(null);
    try {
      await unsubscribePlaylist(c.id);
      exportPoller.removeTarget(key);
      const unsubscribed: PlaylistCollection = {
        ...c,
        subscribed: false,
        id: null,
        matchedTrackCount: 0,
        filePath: null,
        lastGeneratedAtUtc: null
      };
      // When Spotify is disconnected the list only contains subscribed rows, so drop it from view.
      if (!spotifyConnected) {
        collections = collections.filter((x) => collectionKey(x) !== key);
      } else {
        collections = upsertCollectionSorted(collections, unsubscribed);
      }
      // Turning sync off deletes the playlist file at once. Subscribing again writes it back, so
      // this is an Undo rather than a confirmation in front of every switch — held for ten
      // seconds, not sonner's four, so there is time to read it and reach Undo.
      toast(`Stopped syncing “${c.name}”`, {
        description: 'Its playlist file was removed from your library.',
        duration: 10_000,
        action: { label: 'Undo', onClick: () => void onSubscribe(unsubscribed) }
      });
    } catch (err) {
      setBanner({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to remove playlist'
      });
    } finally {
      setBusy(key, false);
    }
  }

  async function onRegenerate() {
    regenerating = true;
    setBanner(null);
    const subscribedKeys = collections.filter((c) => c.subscribed).map(collectionKey);
    try {
      const { requestedAtUtc } = await regenerateExportedPlaylists();
      if (!spotifyConnected) {
        setBanner({
          type: 'success',
          message: 'Spotify is disconnected — synced playlists will export once it is reconnected.'
        });
      } else {
        setBanner({
          type: 'success',
          message:
            'Regenerating synced playlists in the background — this can take a minute. Refreshing…'
        });
        exportPoller.start({
          targetKeys: subscribedKeys,
          requestedAtUtc,
          mode: 'regenerate',
          existingCollections: collections
        });
      }
    } catch (err) {
      setBanner({
        type: 'error',
        message: err instanceof Error ? err.message : 'Failed to start regeneration'
      });
    } finally {
      regenerating = false;
    }
  }

  function coveragePct(c: PlaylistCollection): number {
    if (c.spotifyTrackTotal <= 0) return 0;
    return Math.min(100, Math.round((c.matchedTrackCount / c.spotifyTrackTotal) * 100));
  }

  const subscribedCount = $derived(collections.filter((c) => c.subscribed).length);

  // Sync is a list-row switch now (it was a Sync / Remove button pair): on subscribes, off removes.
  // The switch is bound through a getter/setter: it shows the request's intent while it runs and
  // the collection's real state after, so a failed request puts it back. (A one-way `checked`
  // leaves the thumb flipped over data that did not change.)
  let pendingOn = $state<Record<string, boolean>>({});
  function syncShown(c: PlaylistCollection): boolean {
    const key = collectionKey(c);
    return key in pendingOn ? pendingOn[key] : c.subscribed;
  }
  async function onToggle(c: PlaylistCollection, on: boolean) {
    const key = collectionKey(c);
    pendingOn = { ...pendingOn, [key]: on };
    try {
      if (on) await onSubscribe(c);
      else await onUnsubscribe(c);
    } finally {
      const rest = { ...pendingOn };
      delete rest[key];
      pendingOn = rest;
    }
  }

  function subtitleOf(c: PlaylistCollection): string {
    return collectionSubtitle(c, spotifyConnected);
  }
</script>

{#snippet toolbarActions()}
  <Button
    variant="outline"
    size="sm"
    class="h-8 gap-1.5 px-2.5"
    onclick={() => void onRefresh()}
    busy={loading || refreshing}
  >
    <RefreshCw class={cn('size-4', refreshing && 'animate-spin')} aria-hidden="true" />
    <span class="text-nav-sm">Refresh</span>
  </Button>
  <Button
    variant="outline"
    size="sm"
    class="h-8 gap-1.5 px-2.5"
    onclick={onRegenerate}
    busy={regenerating}
    disabled={subscribedCount === 0}
  >
    {#if regenerating}<Loader2 class="size-4 animate-spin" />{:else}<FileAudio
        class="size-4"
      />{/if}
    <span class="text-nav-sm">Regenerate</span>
  </Button>
{/snippet}

{#snippet moreMenuItems(DropdownMenu: DropdownMenuModule)}
  <DropdownMenu.Item disabled={loading || refreshing} onSelect={() => void onRefresh()}>
    <RefreshCw class={cn(refreshing && 'animate-spin')} /> Refresh status
  </DropdownMenu.Item>
  <DropdownMenu.Item disabled={regenerating || subscribedCount === 0} onSelect={onRegenerate}>
    <FileAudio /> Regenerate playlist files
  </DropdownMenu.Item>
{/snippet}

<div class="flex min-h-0 flex-1 flex-col">
  <ScrollArea class="min-h-0 flex-1" viewportClass="overscroll-contain">
    <!-- The four-line blurb was the longest in the app; the page's own empty and
         not-connected states say the same thing where it's actually needed. -->
    <PageToolbarV2
      title="Playlist sync"
      meta="{subscribedCount.toLocaleString()} of {collections.length.toLocaleString()} synced as playlist files"
      actions={compact ? undefined : toolbarActions}
      more={compact ? moreMenuItems : undefined}
    />

    {#if banner}
      <div bind:this={bannerEl} class="px-4 pt-2 md:px-7">
        <div
          role={banner.type === 'error' ? 'alert' : 'status'}
          aria-live="off"
          class="text-subheadline flex items-start gap-2 rounded-xl py-1 pr-1 pl-4 md:text-sm {banner.type ===
          'success'
            ? 'bg-primary/10 text-foreground'
            : 'bg-destructive/10 text-destructive-text'}"
        >
          {#if banner.type === 'success'}
            <CircleCheck class="text-primary mt-2.5 size-4 shrink-0" aria-hidden="true" />
          {:else}
            <AlertCircle class="mt-2.5 size-4 shrink-0" aria-hidden="true" />
          {/if}
          <p class="flex-1 py-2">{banner.message}</p>
          {#if banner.retryable}
            <Button
              variant="ghost"
              size="sm"
              class="mt-1 h-8 shrink-0 gap-1.5 px-2.5"
              disabled={loading || refreshing}
              onclick={() => void onRefresh()}
            >
              <RefreshCw class={cn('size-3.5', refreshing && 'animate-spin')} aria-hidden="true" />
              Refresh
            </Button>
          {/if}
          <Button
            variant="ghost"
            size="icon"
            class="size-11 shrink-0 rounded-full md:size-8"
            aria-label="Dismiss"
            onclick={dismissBanner}
          >
            <X />
          </Button>
        </div>
      </div>
    {/if}

    {#if loading}
      <div
        role="status"
        class="text-body text-muted-foreground flex items-center justify-center gap-2 py-12 md:text-sm"
      >
        <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading playlists…
      </div>
    {:else if error}
      <div class="px-4 pt-2 md:max-w-3xl md:px-7">
        <LoadErrorState
          variant="banner"
          class="mx-0"
          title="Couldn't load playlists"
          detail={error}
          announceChannel="playlist-sync-error"
          onRetry={() => void load()}
          retrying={loading}
        />
      </div>
    {:else}
      {#if !spotifyConnected}
        <div class="text-body px-4 py-6 md:px-7 md:text-sm">
          {#if spotifyReconnectNeeded}
            <p class="font-medium">Spotify needs reconnecting.</p>
            <p class="text-muted-foreground mt-1">
              {SPOTIFY_LOGIN_ENDED}
              <a href="/spotify" class="mh-inline-link">Open the Spotify page</a>
            </p>
          {:else}
            <p class="font-medium">Spotify isn’t connected.</p>
            <p class="text-muted-foreground mt-1">
              Connect it on the <a href="/spotify" class="mh-inline-link">Spotify</a> page to browse your
              Liked Songs and playlists and choose which to sync.
            </p>
          {/if}
        </div>
      {:else if spotifyError}
        <div class="px-4 pt-2 md:px-7">
          <div
            role="alert"
            aria-live="off"
            class="bg-muted text-muted-foreground text-footnote rounded-xl px-4 py-3 md:text-xs"
          >
            {spotifyError}
          </div>
        </div>
      {/if}

      {#if collections.length === 0}
        <div class="text-muted-foreground px-6 py-16 text-center">
          <ListVideo class="text-muted-foreground mx-auto mb-3 size-8" aria-hidden="true" />
          <p class="text-body text-foreground font-medium md:text-sm">Nothing to show yet.</p>
          <p class="text-subheadline mt-1 md:text-sm">
            {#if spotifyConnected}
              No Liked Songs or playlists were found on your Spotify account.
            {:else}
              {spotifyReconnectNeeded ? 'Reconnect' : 'Connect'} Spotify to pick playlists to sync.
            {/if}
          </p>
        </div>
      {:else}
        <!-- One row per collection with a Sync switch; a synced row shows its coverage as a thin bar
             and the file it writes. -->
        <ul class="pt-2 md:max-w-3xl" aria-label="Collections">
          {#each collections as c (collectionKey(c))}
            {@const pct = coveragePct(c)}
            {@const busy = busyKeys.has(collectionKey(c))}
            <li class="group/row md:hover:bg-accent flex items-center gap-3 pl-4 md:px-7">
              {#if c.imageUrl}
                <img
                  src={c.imageUrl}
                  alt=""
                  class="mt-2.5 size-11 shrink-0 self-start rounded-sm object-cover md:mt-0 md:size-10 md:self-center"
                />
              {:else}
                <div
                  class="bg-muted mt-2.5 flex size-11 shrink-0 items-center justify-center self-start rounded-sm md:mt-0 md:size-10 md:self-center"
                  aria-hidden="true"
                >
                  {#if c.kind === 'LikedSongs'}
                    <Heart class="text-primary size-5" />
                  {:else}
                    <Music2 class="text-muted-foreground size-5" />
                  {/if}
                </div>
              {/if}
              <div
                class="after:bg-separator relative flex min-h-16 min-w-0 flex-1 items-center gap-3 self-stretch py-2.5 pr-4 after:absolute after:inset-x-0 after:bottom-0 after:h-(--hairline) group-last/row:after:hidden md:min-h-14 md:pr-0"
              >
                <div class="min-w-0 flex-1">
                  <div class="text-body truncate md:text-sm md:font-medium">{c.name}</div>
                  <div
                    class="text-subheadline text-muted-foreground truncate tabular-nums md:text-xs"
                  >
                    {subtitleOf(c)}
                  </div>
                  {#if c.subscribed && c.lastGeneratedAtUtc}
                    <LinearProgress
                      label="{c.name} coverage"
                      value={pct}
                      max={100}
                      class="mt-1.5 max-w-80"
                    />
                  {/if}
                  {#if c.subscribed && c.filePath}
                    <div
                      class="text-footnote text-muted-foreground md:text-nav-xs mt-1 truncate text-left font-mono [direction:rtl]"
                      title={c.filePath}
                    >
                      <bdi>{c.filePath}</bdi>
                    </div>
                  {/if}
                </div>
                {#if busy}
                  <Loader2
                    class="text-muted-foreground size-4 shrink-0 animate-spin"
                    aria-hidden="true"
                  />
                {/if}
                <Switch
                  bind:checked={() => syncShown(c), (on) => void onToggle(c, on)}
                  disabled={busy || (c.subscribed && c.id == null)}
                  aria-label="Sync {c.name}"
                />
              </div>
            </li>
          {/each}
        </ul>
        <p class="text-footnote text-muted-foreground px-4 pt-2 md:px-7 md:text-xs">
          Synced collections are written as playlist files in your library, for Navidrome, Plex and
          Jellyfin. Turning one off removes its file; turning it back on writes it again.
        </p>
      {/if}
    {/if}
  </ScrollArea>
</div>

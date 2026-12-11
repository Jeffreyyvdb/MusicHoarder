<script lang="ts">
  import { isSubmitEnter } from '#lib/keyboard.ts';
  import { untrack } from 'svelte';
  import {
    AlertTriangle,
    CircleCheck,
    Clapperboard,
    ListMusic,
    ListVideo,
    Loader2,
    Music
  } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Switch } from '#lib/components/ui/switch/index.ts';
  import { page } from '$app/state';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import {
    ApiError,
    fetchSettings,
    importTrack,
    playlistProviderLabel,
    resolveDiscoverUrl,
    resolveImportUrl,
    subscribeToResolvedPlaylist,
    type DiscoverResolveResult,
    type ImportResolveResult
  } from '#lib/api-client.ts';
  import { addLinkDialog } from '#lib/stores/add-link-dialog.svelte.ts';
  import { notifyWishlistActivity } from '#lib/wishlist-progress.ts';

  // One BottomSheet at every width: a bottom sheet with a grabber below md (four fields in a
  // vertically-centred box used to end up under the iOS keyboard with nowhere to scroll), a centred
  // dialog above it. iOS sheet conventions: Cancel leading, the one prominent action — Add /
  // Subscribe — trailing, and the form as inset-grouped cells with 16px fields so iOS never zooms
  // on focus.
  const blurb = 'Paste a Spotify track, YouTube video, or playlist link.';

  const admin = $derived(isAdmin(page.data.user));

  let url = $state('');
  let resolving = $state(false);
  let resolved = $state<ImportResolveResult | null>(null);
  let title = $state('');
  let artist = $state('');
  let album = $state('');
  type ImportError = {
    kind: 'editorial' | 'generic';
    message: string;
    field: 'url' | 'title' | null;
  };

  let error = $state<ImportError | null>(null);
  const errorId = $props.id();
  let submitting = $state(false);
  let done = $state<string | null>(null);
  let downloadVideo = $state(false);
  let urlInput = $state<HTMLInputElement | null>(null);
  // A pasted playlist link resolves to a playlist to subscribe to rather than a track to add.
  let playlist = $state<DiscoverResolveResult | null>(null);
  let subscribing = $state(false);
  // Deploy-time switch: whether subscribing also auto-downloads. null until settings load.
  let downloadsEnabled = $state<boolean | null>(null);
  let settingsLoaded = false;
  // A Spotify playlist is read through the library owner's Spotify account, so only an admin may subscribe to one.
  const spotifyBlocked = $derived(!admin && playlist?.provider === 'spotify');

  // Clear transient state whenever the sheet closes so it reopens fresh.
  $effect(() => {
    if (!addLinkDialog.isOpen) {
      url = '';
      resolved = null;
      title = '';
      artist = '';
      album = '';
      error = null;
      done = null;
      resolving = false;
      submitting = false;
      playlist = null;
      subscribing = false;
      return;
    }

    if (!settingsLoaded) {
      settingsLoaded = true;
      void (async () => {
        try {
          downloadsEnabled = (await fetchSettings()).downloads.enabled;
        } catch {
          // Non-fatal — fall back to wishlist wording.
        }
      })();
    }
  });

  // Opened with a link in hand: fill it in and look it up at once, as if it had been pasted.
  $effect(() => {
    const seq = addLinkDialog.seq;
    const link = addLinkDialog.initialUrl;
    if (!addLinkDialog.isOpen || !link) return;
    void seq;
    // Untracked: the lookup reads the field, and typing in it must not start this again.
    untrack(() => {
      url = link;
      void onResolve();
    });
  });

  function toResolveError(err: unknown, fallback: string): ImportError {
    if (err instanceof ApiError && err.code === 'spotify_editorial_blocked') {
      return { kind: 'editorial', message: err.message, field: 'url' };
    }
    return {
      kind: 'generic',
      message: err instanceof Error ? err.message : fallback,
      field: 'url'
    };
  }

  async function onResolve() {
    const u = url.trim();
    if (!u) return;
    resolving = true;
    error = null;
    resolved = null;
    playlist = null;
    done = null;
    try {
      const r = await resolveImportUrl(u);
      resolved = r;
      title = r.title;
      artist = r.artist;
      // Pre-filled with the release the source knows, or (for a plain YouTube video) the single name
      // the track would be filed under — so the album folder is never a surprise "Unknown Album".
      album = r.album ?? r.title;
      // A pasted YouTube link IS the video — default the clip download on there; Spotify
      // imports would fetch a video by search, so leave that an explicit opt-in.
      downloadVideo = r.source === 'youtube';
    } catch (err) {
      if (err instanceof ApiError && err.code === 'playlist_link') {
        // Not one track: offer to keep the playlist in sync.
        try {
          playlist = await resolveDiscoverUrl(u);
        } catch (inner) {
          error = toResolveError(inner, 'Could not read that playlist.');
        }
      } else {
        error = toResolveError(err, 'Could not resolve that link.');
      }
    } finally {
      resolving = false;
    }
  }

  async function onSubscribe() {
    const p = playlist;
    if (!p || p.subscribed) return;
    subscribing = true;
    error = null;
    try {
      const res = await subscribeToResolvedPlaylist(p);
      notifyWishlistActivity();
      playlist = { ...p, subscribed: true };
      addLinkDialog.onPlaylistSubscribed?.(p, res);
      done =
        p.provider === 'youtube'
          ? `Subscribed to “${p.title}”. Its videos go on your wishlist${
              downloadsEnabled ? ' and download automatically' : ' as they are read'
            }.`
          : `Subscribed to “${p.title}”. Its tracks go on your wishlist${
              downloadsEnabled ? ' and download automatically' : ' as they are read'
            }.`;
    } catch (err) {
      error = {
        kind: 'generic',
        message: err instanceof Error ? err.message : 'Could not subscribe to the playlist.',
        field: null
      };
    } finally {
      subscribing = false;
    }
  }

  async function onConfirm() {
    const r = resolved;
    if (!r) return;
    if (!title.trim()) {
      error = { kind: 'generic', message: 'A title is required.', field: 'title' };
      return;
    }
    submitting = true;
    error = null;
    try {
      const res = await importTrack({
        source: r.source,
        title: title.trim(),
        artist: artist.trim(),
        album: album.trim() || undefined,
        durationMs: r.durationMs,
        coverUrl: r.coverUrl,
        spotifyTrackId: r.spotifyTrackId,
        isrc: r.isrc,
        sourceUrl: r.sourceUrl,
        downloadMusicVideo: admin ? downloadVideo : false
      });
      done = res.jobStarted
        ? 'Downloading now — it’ll appear in your library once processed.'
        : 'Queued — it’ll download on the next sweep.';
      notifyWishlistActivity();
      // Reset the preview so another link starts clean.
      resolved = null;
      url = '';
      title = '';
      artist = '';
      album = '';
    } catch (err) {
      error = {
        kind: 'generic',
        message: err instanceof Error ? err.message : 'Could not queue the download.',
        field: null
      };
    } finally {
      submitting = false;
    }
  }

  function onKeydown(e: KeyboardEvent) {
    if (isSubmitEnter(e) && !resolving && url.trim()) {
      e.preventDefault();
      void onResolve();
    }
  }

  function formatDuration(ms: number): string | null {
    if (!ms || ms <= 0) return null;
    const total = Math.round(ms / 1000);
    const m = Math.floor(total / 60);
    const s = total % 60;
    return `${m}:${s.toString().padStart(2, '0')}`;
  }

  const duration = $derived(resolved ? formatDuration(resolved.durationMs) : null);
  const canAdd = $derived(resolved != null && !submitting && title.trim().length > 0);

  // A borderless field that fills its cell, as in an iOS form; the enclosing GroupedList.Row draws
  // the inset focus-visible and invalid rings.
  const cellInput =
    'placeholder:text-muted-foreground text-body min-w-0 flex-1 bg-transparent py-2.5 focus-visible:outline-hidden disabled:opacity-50 md:py-1.5 md:text-sm';
  const cellLabel = 'text-body w-16 shrink-0 md:text-sm';
</script>

{#snippet status()}
  {#if error}
    <span id={errorId} role="alert" class="text-destructive-text flex items-start gap-1.5">
      <AlertTriangle class="mt-px size-4 shrink-0" />
      {#if error.kind === 'editorial'}
        <span class="min-w-0 flex-1">
          <span class="block font-medium">Spotify won't let this app read that playlist.</span>
          <span class="mt-0.5 block">{error.message}</span>
        </span>
      {:else}
        <span>{error.message}</span>
      {/if}
    </span>
  {:else if done}
    <span role="status" class="text-foreground flex items-start gap-1.5">
      <CircleCheck class="text-primary mt-px size-4 shrink-0" />
      <span>{done}</span>
    </span>
  {/if}
{/snippet}

<BottomSheet.Root
  bind:open={addLinkDialog.isOpen}
  title="Add from link"
  description={blurb}
  onOpenAutoFocus={(e) => {
    // Straight into the link field: the whole point of the sheet is pasting one.
    e.preventDefault();
    urlInput?.focus();
  }}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => addLinkDialog.close()}
      >{done ? 'Close' : 'Cancel'}</BottomSheet.Action
    >
  {/snippet}
  {#snippet trailing()}
    {#if playlist}
      <BottomSheet.Action
        prominent
        onclick={onSubscribe}
        disabled={subscribing || playlist.subscribed || spotifyBlocked}
      >
        {#if subscribing}
          <Loader2 class="size-4 animate-spin" /> Subscribing…
        {:else}
          Subscribe
        {/if}
      </BottomSheet.Action>
    {:else}
      <BottomSheet.Action prominent onclick={onConfirm} disabled={!canAdd}>
        {#if submitting}
          <Loader2 class="size-4 animate-spin" /> Adding…
        {:else}
          Add
        {/if}
      </BottomSheet.Action>
    {/if}
  {/snippet}

  <div class="flex flex-col gap-7 pt-1">
    <GroupedList.Section footer={error || done ? status : undefined}>
      <GroupedList.Row>
        <span class="flex items-center gap-2">
          <input
            bind:this={urlInput}
            bind:value={url}
            type="url"
            inputmode="url"
            autocapitalize="off"
            autocorrect="off"
            spellcheck={false}
            enterkeyhint="go"
            class={cellInput}
            placeholder="Spotify, Deezer, or YouTube link"
            onkeydown={onKeydown}
            disabled={resolving}
            aria-label="Track or playlist link"
            aria-invalid={error?.field === 'url' || undefined}
            aria-describedby={error?.field === 'url' ? errorId : undefined}
          />
          <BottomSheet.Action
            onclick={onResolve}
            disabled={resolving || !url.trim()}
            class="shrink-0"
          >
            {#if resolving}
              <Loader2 class="size-4 animate-spin" />
              <span class="sr-only">Finding…</span>
            {:else}
              Find
            {/if}
          </BottomSheet.Action>
        </span>
      </GroupedList.Row>
    </GroupedList.Section>

    {#if playlist}
      {@const p = playlist}
      <GroupedList.Section
        header="Playlist"
        footer={spotifyBlocked
          ? 'Only the library owner can subscribe to a Spotify playlist. Find it under Discover instead if it is in the archive, or paste a Spotify track link.'
          : downloadsEnabled
            ? p.provider === 'youtube' && admin
              ? 'Every video on it — and each one you add to it later — goes on your wishlist and downloads automatically, with its music video.'
              : 'Every track on it — and each one added to it later — goes on your wishlist and downloads automatically.'
            : p.provider === 'youtube' && admin
              ? 'Every video on it — and each one you add to it later — goes on your wishlist, to download with its music video.'
              : 'Every track on it — and each one added to it later — goes on your wishlist, to download.'}
      >
        <GroupedList.Row>
          {#snippet leading()}
            {#if p.coverUrl}
              <img
                src={p.coverUrl}
                alt=""
                class="size-14 shrink-0 rounded-md object-cover"
                referrerpolicy="no-referrer"
              />
            {:else}
              <span class="bg-muted flex size-14 shrink-0 items-center justify-center rounded-md">
                {#if p.provider === 'youtube'}
                  <ListVideo class="text-muted-foreground size-6" />
                {:else}
                  <ListMusic class="text-muted-foreground size-6" />
                {/if}
              </span>
            {/if}
          {/snippet}
          <span class="flex min-w-0 flex-col">
            <span class="text-headline truncate md:text-sm">{p.title}</span>
            <span class="text-subheadline text-muted-foreground md:text-xs">
              {playlistProviderLabel(p.provider)} · {p.trackCount.toLocaleString()}
              {p.provider === 'youtube' ? 'video' : 'track'}{p.trackCount === 1 ? '' : 's'}
            </span>
          </span>
          {#snippet trailing()}
            {#if p.subscribed}
              <span class="text-primary text-subheadline flex items-center gap-1.5 md:text-xs">
                <CircleCheck class="size-5 md:size-4" aria-hidden="true" /> Subscribed
              </span>
            {/if}
          {/snippet}
        </GroupedList.Row>
      </GroupedList.Section>
    {/if}

    {#if resolved}
      <GroupedList.Section
        header="Details"
        footer="The album names the folder and its cover. Left blank, the track is filed as a single named after itself."
      >
        <GroupedList.Row>
          {#snippet leading()}
            {#if resolved?.coverUrl}
              <img
                src={resolved.coverUrl}
                alt=""
                class="size-14 shrink-0 rounded-md object-cover"
                referrerpolicy="no-referrer"
              />
            {:else}
              <span class="bg-muted flex size-14 shrink-0 items-center justify-center rounded-md">
                <Music class="text-muted-foreground size-6" />
              </span>
            {/if}
          {/snippet}
          <span class="text-subheadline text-muted-foreground flex items-center gap-1.5 md:text-sm">
            {#if resolved.source === 'youtube'}
              <Clapperboard class="size-4" /> YouTube
            {:else}
              <Music class="size-4" /> Spotify
            {/if}
            {#if duration}<span class="tabular-nums">· {duration}</span>{/if}
          </span>
        </GroupedList.Row>
        <GroupedList.Row>
          <span class="flex items-center gap-3">
            <label for="import-title" class={cellLabel}>Title</label>
            <input
              id="import-title"
              class={cellInput}
              bind:value={title}
              disabled={submitting}
              autocorrect="off"
              spellcheck={false}
              aria-invalid={error?.field === 'title' || undefined}
              aria-describedby={error?.field === 'title' ? errorId : undefined}
            />
          </span>
        </GroupedList.Row>
        <GroupedList.Row>
          <span class="flex items-center gap-3">
            <label for="import-artist" class={cellLabel}>Artist</label>
            <input
              id="import-artist"
              class={cellInput}
              bind:value={artist}
              disabled={submitting}
              autocorrect="off"
              spellcheck={false}
            />
          </span>
        </GroupedList.Row>
        <GroupedList.Row>
          <span class="flex items-center gap-3">
            <label for="import-album" class={cellLabel}>Album</label>
            <input
              id="import-album"
              class={cellInput}
              bind:value={album}
              placeholder={title || 'Album'}
              disabled={submitting}
              autocorrect="off"
              spellcheck={false}
            />
          </span>
        </GroupedList.Row>
      </GroupedList.Section>

      {#if admin}
        <GroupedList.Section>
          <GroupedList.Row
            label="Also download the music video"
            sublabel="Plays muted behind the full-screen player, synced to the song."
          >
            {#snippet trailing()}
              <Switch
                checked={downloadVideo}
                onCheckedChange={(v: boolean) => (downloadVideo = v)}
                disabled={submitting}
                aria-label="Also download the music video"
              />
            {/snippet}
          </GroupedList.Row>
        </GroupedList.Section>
      {/if}
    {/if}
  </div>
</BottomSheet.Root>

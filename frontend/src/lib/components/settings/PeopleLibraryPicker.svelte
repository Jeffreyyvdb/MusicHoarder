<script lang="ts">
  import { tick } from 'svelte';
  import { Loader2, RefreshCw, X } from '@lucide/svelte';
  import * as Command from '#lib/components/ui/command/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import {
    getArtistImageUrl,
    getSongCoverUrl,
    type AlbumSummaryDto,
    type FriendGrantView
  } from '#lib/api-client.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    filterPickerAlbums,
    filterPickerArtists,
    formatAlbumMeta,
    formatArtistMeta,
    isAlbumCoveredByGrants,
    isArtistCoveredByGrants,
    MAX_PICKER_RESULTS,
    type PickerArtist,
    type PickerSelection
  } from '#lib/components/settings/people-library-picker.ts';

  type Props = {
    /** Stable control id matching the parent FieldRow's `for`. */
    id: string;
    scope: 'album' | 'artist';
    albums: AlbumSummaryDto[];
    artists: PickerArtist[];
    grants: FriendGrantView[];
    loading?: boolean;
    loadError?: string | null;
    onRetry: () => void;
    selected: PickerSelection | null;
    onSelect: (selection: PickerSelection) => void;
    onClear: () => void;
    /** Optional callback when the user edits the search query (used to clear stale validation errors). */
    onQueryChange?: () => void;
    describedBy?: string;
    invalid?: true | undefined;
    busy?: boolean;
    /** Bindable search text (primarily useful for tests or controlled resets). */
    query?: string;
    /** Bindable popover open state. */
    open?: boolean;
  };

  let {
    id,
    scope,
    albums,
    artists,
    grants,
    loading = false,
    loadError = null,
    onRetry,
    selected,
    onSelect,
    onClear,
    onQueryChange,
    describedBy,
    invalid,
    busy = false,
    query = $bindable(''),
    open = $bindable(false)
  }: Props = $props();

  let inputEl = $state<HTMLInputElement | null>(null);
  let highlighted = $state('');
  let closeTimer: ReturnType<typeof setTimeout> | null = null;

  function cancelScheduledClose() {
    if (closeTimer !== null) {
      clearTimeout(closeTimer);
      closeTimer = null;
    }
  }

  $effect(() => () => cancelScheduledClose());

  const matchingAlbums = $derived(
    scope === 'album' ? filterPickerAlbums(albums, query, MAX_PICKER_RESULTS) : []
  );
  const matchingArtists = $derived(
    scope === 'artist' ? filterPickerArtists(artists, query, MAX_PICKER_RESULTS) : []
  );

  const resultCount = $derived(scope === 'album' ? matchingAlbums.length : matchingArtists.length);

  const emptyMessage = $derived.by(() => {
    if (scope === 'album') {
      return albums.length === 0
        ? 'Your library has no albums yet.'
        : 'No matching albums in your library';
    }
    return artists.length === 0
      ? 'Your library has no artists yet.'
      : 'No matching artists in your library';
  });

  type PickerDisplayItem = {
    key: string;
    artist: string;
    title: string;
    coverUrl: string | null;
    meta: string;
    corner: number;
    covered: boolean;
    onSelect: () => void;
  };

  const activeSelection = $derived(selected && selected.scope === scope ? selected : null);

  const selectedItem = $derived.by<PickerDisplayItem | null>(() => {
    if (!activeSelection) return null;
    if (activeSelection.scope === 'album') {
      return {
        key: activeSelection.key,
        artist: activeSelection.artist,
        title: activeSelection.album,
        coverUrl:
          activeSelection.coverSongId != null ? getSongCoverUrl(activeSelection.coverSongId) : null,
        meta: formatAlbumMeta({
          artist: activeSelection.artist,
          year: activeSelection.year,
          trackCount: activeSelection.trackCount
        }),
        corner: 6,
        covered: false,
        onSelect: () => {}
      };
    }
    return {
      key: activeSelection.key,
      artist: activeSelection.artist,
      title: activeSelection.artist,
      coverUrl: getArtistImageUrl(activeSelection.artist),
      meta: formatArtistMeta({ albumCount: activeSelection.albumCount }),
      corner: 18,
      covered: false,
      onSelect: () => {}
    };
  });

  const displayItems = $derived.by<PickerDisplayItem[]>(() => {
    if (scope === 'album') {
      return matchingAlbums.map((album) => ({
        key: album.key,
        artist: album.artist,
        title: album.title,
        coverUrl: album.coverSongId != null ? getSongCoverUrl(album.coverSongId) : null,
        meta: formatAlbumMeta(album),
        corner: 6,
        covered: isAlbumCoveredByGrants(album, grants),
        onSelect: () => selectAlbum(album)
      }));
    }
    return matchingArtists.map((artist) => ({
      key: artist.key,
      artist: artist.name,
      title: artist.name,
      coverUrl: getArtistImageUrl(artist.name),
      meta: formatArtistMeta(artist),
      corner: 20,
      covered: isArtistCoveredByGrants(artist.name, grants),
      onSelect: () => selectArtist(artist)
    }));
  });

  // Reset transient query and popover state when switching between album and artist scopes.
  let previousScope: 'album' | 'artist' | null = null;
  $effect(() => {
    if (previousScope !== null && previousScope !== scope) {
      query = '';
      open = false;
      highlighted = '';
    }
    previousScope = scope;
  });

  // Announce search results to screen readers while the user filters the combobox.
  let lastAnnouncement = '';
  $effect(() => {
    if (!open || activeSelection || loading || loadError) {
      lastAnnouncement = '';
      return;
    }
    const trimmed = query.trim();
    if (!trimmed) {
      lastAnnouncement = '';
      return;
    }
    const message =
      resultCount === 0
        ? `${emptyMessage}.`
        : resultCount === 1
          ? `1 matching ${scope} in your library.`
          : `${resultCount} matching ${scope}s in your library.`;
    if (message !== lastAnnouncement) {
      lastAnnouncement = message;
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'people-picker'
      });
    }
  });

  function selectAlbum(album: AlbumSummaryDto) {
    if (busy || isAlbumCoveredByGrants(album, grants)) return;
    onSelect({
      scope: 'album',
      key: album.key,
      artist: album.artist,
      album: album.title,
      year: album.year,
      trackCount: album.trackCount,
      coverSongId: album.coverSongId
    });
    query = '';
    open = false;
    highlighted = '';
    liveAnnouncer.announce(`Selected ${album.title} by ${album.artist}.`, {
      politeness: 'polite',
      channel: 'people-picker'
    });
  }

  function selectArtist(artist: PickerArtist) {
    if (busy || isArtistCoveredByGrants(artist.name, grants)) return;
    onSelect({
      scope: 'artist',
      key: artist.key,
      artist: artist.name,
      albumCount: artist.albumCount
    });
    query = '';
    open = false;
    highlighted = '';
    liveAnnouncer.announce(`Selected ${artist.name}.`, {
      politeness: 'polite',
      channel: 'people-picker'
    });
  }

  async function clearSelection() {
    if (busy) return;
    onClear();
    query = '';
    open = true;
    liveAnnouncer.announce('Selection cleared.', {
      politeness: 'polite',
      channel: 'people-picker'
    });
    await tick();
    inputEl?.focus();
  }

  function clearQuery() {
    query = '';
    onQueryChange?.();
    inputEl?.focus();
  }

  function handleInputKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      if (open) {
        e.preventDefault();
        e.stopPropagation();
        open = false;
      } else if (query.length > 0) {
        e.preventDefault();
        e.stopPropagation();
        query = '';
        onQueryChange?.();
      }
      return;
    }
    if ((e.key === 'ArrowDown' || e.key === 'ArrowUp') && !open) {
      open = true;
    }
  }

  function handleFocusIn() {
    cancelScheduledClose();
  }

  function handleFocusOut(e: FocusEvent) {
    const next = e.relatedTarget as Node | null;
    if (next && e.currentTarget instanceof HTMLElement && e.currentTarget.contains(next)) {
      return;
    }
    // Defer closing slightly so clicking a control below the inline results list
    // (such as "Share with {name}") completes its click before the list collapses.
    cancelScheduledClose();
    closeTimer = setTimeout(() => {
      closeTimer = null;
      open = false;
    }, 150);
  }
</script>

{#snippet pickerItemMedia(item: PickerDisplayItem, variant: 'chip' | 'row')}
  <div class="flex min-w-0 flex-1 items-center gap-3">
    <Cover
      artist={item.artist}
      title={item.title}
      coverUrl={item.coverUrl}
      size={variant === 'chip' ? 36 : 40}
      corner={item.corner}
      class="shrink-0"
    />
    <div class="min-w-0 flex-1">
      <div
        class="text-body text-foreground truncate {variant === 'chip'
          ? 'font-medium'
          : 'font-semibold'} md:text-sm"
      >
        {item.title}
      </div>
      <div class="text-footnote text-muted-foreground truncate md:text-xs">
        {item.meta}
      </div>
    </div>
  </div>
{/snippet}

{#if loading && albums.length === 0}
  <div class="relative w-full">
    <input
      {id}
      type="text"
      disabled
      aria-busy="true"
      aria-describedby={describedBy}
      class="border-control-border bg-input h-11 w-full cursor-not-allowed rounded-lg border px-3 text-base md:h-8 md:px-2.5 md:text-sm"
    />
    <div
      role="status"
      class="text-muted-foreground pointer-events-none absolute inset-0 flex items-center gap-2 px-3 text-base md:px-2.5 md:text-sm"
    >
      <Loader2 class="size-4 shrink-0 animate-spin" aria-hidden="true" />
      <span>Loading your library…</span>
    </div>
  </div>
{:else if loadError && albums.length === 0}
  <div
    role="alert"
    class="border-destructive-text bg-card flex flex-wrap items-center justify-between gap-2 rounded-lg border px-3 py-2.5 text-sm"
  >
    <span class="text-destructive-text min-w-0 flex-1">{loadError}</span>
    <Button
      {id}
      type="button"
      variant="outline"
      size="sm"
      class="shrink-0"
      onclick={onRetry}
      aria-describedby={describedBy}
    >
      <RefreshCw class="size-3.5" aria-hidden="true" />
      Retry
    </Button>
  </div>
{:else if activeSelection && selectedItem}
  <div
    data-slot="library-picker-chip"
    class="border-control-border bg-muted flex items-center justify-between gap-3 rounded-lg border px-3 py-2"
  >
    {@render pickerItemMedia(selectedItem, 'chip')}
    <Button
      {id}
      type="button"
      variant="ghost"
      size="icon"
      class="text-muted-foreground -my-1 -mr-1.5 shrink-0 rounded-full pointer-coarse:size-11"
      aria-label={activeSelection.scope === 'album'
        ? `Clear selected album ${activeSelection.album}`
        : `Clear selected artist ${activeSelection.artist}`}
      title="Clear selection"
      aria-busy={busy || undefined}
      onclick={() => void clearSelection()}
    >
      <X class="size-4" aria-hidden="true" />
    </Button>
  </div>
{:else}
  <div class="relative w-full" onfocusin={handleFocusIn} onfocusout={handleFocusOut}>
    <Command.Root
      label={scope === 'album' ? 'Search your library albums' : 'Search your library artists'}
      shouldFilter={false}
      bind:value={highlighted}
      class="overflow-visible rounded-none! bg-transparent p-0 [&_[data-slot=command-input-wrapper]]:p-0"
    >
      <div class="relative">
        <Command.Input
          {id}
          bind:ref={inputEl}
          bind:value={query}
          placeholder={scope === 'album'
            ? 'Search your library…'
            : 'Search artists in your library…'}
          aria-invalid={invalid}
          aria-describedby={describedBy}
          aria-expanded={open}
          aria-labelledby={null}
          aria-busy={busy || undefined}
          class={query.length > 0 ? 'pr-8' : undefined}
          onfocus={() => (open = true)}
          oninput={() => {
            open = true;
            onQueryChange?.();
          }}
          onkeydown={handleInputKeydown}
        />
        {#if query.length > 0}
          <button
            type="button"
            class="text-muted-foreground hover:text-foreground focus-visible:ring-ring absolute top-1/2 right-2 -translate-y-1/2 rounded-full p-1 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            aria-label="Clear search"
            onmousedown={(e) => e.preventDefault()}
            onclick={clearQuery}
          >
            <X class="size-4" aria-hidden="true" />
          </button>
        {/if}
      </div>

      {#if open}
        <!-- Inline in flow (not position: absolute) so GroupedList.Section's overflow-hidden
             never clips the results popover on desktop or mobile. -->
        <div
          class="border-control-border bg-popover mt-1.5 overflow-hidden rounded-xl border shadow-md"
        >
          <Command.List
            aria-label={scope === 'album' ? 'Matching albums' : 'Matching artists'}
            onmousedown={(e) => e.preventDefault()}
            class="divide-separator max-h-72 [&_.cn-command-item-indicator]:hidden"
          >
            {#if resultCount === 0}
              <Command.Empty
                forceMount
                class="text-muted-foreground px-3.5 py-5 text-center text-sm"
              >
                {emptyMessage}
              </Command.Empty>
            {:else}
              {#each displayItems as item (item.key)}
                <Command.Item
                  value={item.key}
                  disabled={item.covered}
                  onSelect={item.onSelect}
                  class="border-separator flex items-center justify-between gap-3 rounded-none border-b px-3.5 py-2.5 last:border-b-0"
                >
                  {@render pickerItemMedia(item, 'row')}
                  {#if item.covered}
                    <span
                      data-slot="already-shared-label"
                      class="text-footnote text-muted-foreground shrink-0 md:text-xs"
                    >
                      Already shared
                    </span>
                  {/if}
                </Command.Item>
              {/each}
            {/if}
          </Command.List>
        </div>
      {/if}
    </Command.Root>
  </div>
{/if}

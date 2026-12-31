<script lang="ts">
  import { untrack } from 'svelte';
  import { goto } from '$app/navigation';
  import { page } from '$app/state';
  import { toast } from 'svelte-sonner';
  import {
    ArrowUpDown,
    AudioLines,
    ChevronRight,
    Ellipsis,
    Folder,
    FolderOpen,
    ListPlus,
    ListStart,
    Play,
    Search,
    Shuffle
  } from '@lucide/svelte';
  import {
    coverUrlForFolderTrack,
    fetchLibraryFolders,
    fetchLibraryFolderTracks,
    folderTrackToPlayerSong,
    type LibraryFolderNode,
    type LibraryFolderTrack
  } from '#lib/api/folders.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import { cleanDisplayName, formatDuration } from '#lib/formatters.ts';
  import {
    FOLDER_SORT_KEYS,
    FOLDER_SORT_LABELS,
    filterFolderTracks,
    findFolderNode,
    folderBreadcrumbs,
    folderHref,
    folderPlaybackSource,
    formatFolderHeaderMeta,
    formatSubfolderRowMeta,
    formatTrackBadge,
    isFolderSort,
    normalizeFolderPath,
    querySubfolders,
    type FolderSort
  } from '#lib/library-folders.ts';
  import { playerStore, type QueueAddOutcome } from '#lib/stores/player.svelte.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    query: string;
    onClearSearch?: () => void;
    onCountsChange?: (counts: { shown: number; total: number }) => void;
  };

  let { query, onClearSearch, onCountsChange }: Props = $props();

  let sort = $state<FolderSort>('name');
  let rootNode = $state<LibraryFolderNode | null>(null);
  let treeLoading = $state(true);
  let treeError = $state<string | null>(null);

  let tracks = $state<LibraryFolderTrack[]>([]);
  let tracksLoading = $state(false);
  let tracksError = $state<string | null>(null);

  let actionPendingPath = $state<string | null>(null);

  const requestedPath = $derived(normalizeFolderPath(page.url.searchParams.get('folder')));
  const currentNode = $derived(
    rootNode ? (findFolderNode(rootNode, requestedPath) ?? rootNode) : null
  );
  const effectivePath = $derived(currentNode?.path ?? '');
  const breadcrumbs = $derived(folderBreadcrumbs(effectivePath));

  const visibleSubfolders = $derived(querySubfolders(currentNode, query, sort));
  const visibleTracks = $derived(filterFolderTracks(tracks, query));

  const totalItemsInFolder = $derived((currentNode?.children.length ?? 0) + tracks.length);
  const shownItemsInFolder = $derived(visibleSubfolders.length + visibleTracks.length);

  $effect(() => {
    onCountsChange?.({ shown: shownItemsInFolder, total: totalItemsInFolder });
  });

  async function loadTree() {
    treeLoading = true;
    treeError = null;
    try {
      rootNode = await fetchLibraryFolders();
    } catch (err) {
      treeError = err instanceof Error ? err.message : 'Could not load folders.';
    } finally {
      treeLoading = false;
    }
  }

  $effect(() => {
    void untrack(loadTree);
  });

  $effect(() => {
    if (!rootNode) return;
    const pathToLoad = effectivePath;
    const controller = new AbortController();
    tracksLoading = true;
    tracksError = null;

    void fetchLibraryFolderTracks(pathToLoad, false, controller.signal)
      .then((res) => {
        if (controller.signal.aborted) return;
        tracks = res.tracks;
      })
      .catch((err) => {
        if (controller.signal.aborted) return;
        tracks = [];
        tracksError = err instanceof Error ? err.message : 'Could not load folder tracks.';
      })
      .finally(() => {
        if (!controller.signal.aborted) {
          tracksLoading = false;
        }
      });

    return () => controller.abort();
  });

  function openFolder(path: string) {
    void goto(folderHref(path));
  }

  function announceQueueOutcome(outcome: QueueAddOutcome, label: string, where: 'next' | 'last') {
    if (outcome === 'queued') {
      toast.success(where === 'next' ? `Playing ${label} next` : `Added ${label} to queue`);
    } else if (outcome === 'started') {
      toast.success(`Playing ${label}`);
    } else if (outcome === 'elsewhere') {
      toast.info('Playback is controlled on another device.');
    } else {
      toast.error('No playable tracks found in this folder.');
    }
  }

  async function runFolderPlayback(
    node: LibraryFolderNode,
    mode: 'play' | 'shuffle' | 'next' | 'queue'
  ) {
    if (actionPendingPath !== null) return;
    actionPendingPath = node.path;
    try {
      const response = await fetchLibraryFolderTracks(node.path, true);
      const songs = response.tracks.map(folderTrackToPlayerSong);
      if (songs.length === 0) {
        toast.info('No playable tracks in this folder.');
        return;
      }

      const source = folderPlaybackSource(node);
      if (mode === 'play' || mode === 'shuffle') {
        await playerStore.startQueue(songs, 0, {
          shuffle: mode === 'shuffle',
          source
        });
      } else if (mode === 'next') {
        const outcome = playerStore.addManyToQueue(songs, 'next');
        announceQueueOutcome(outcome, source.label, 'next');
      } else {
        const outcome = playerStore.addManyToQueue(songs, 'last');
        announceQueueOutcome(outcome, source.label, 'last');
      }
    } catch (err) {
      toast.error(err instanceof Error ? err.message : 'Could not load tracks for folder.');
    } finally {
      actionPendingPath = null;
    }
  }

  function playTrackAt(index: number) {
    if (!currentNode || visibleTracks.length === 0) return;
    const songs = visibleTracks.map(folderTrackToPlayerSong);
    void playerStore.startQueue(songs, index, {
      shuffle: false,
      source: folderPlaybackSource(currentNode)
    });
  }

  function queueTrack(track: LibraryFolderTrack, where: 'next' | 'last') {
    const song = folderTrackToPlayerSong(track);
    const outcome = playerStore.addToQueue(song, where);
    announceQueueOutcome(outcome, song.title, where);
  }

  function formatTrackIndex(index: number, track: LibraryFolderTrack): string {
    const num = track.trackNumber ?? index + 1;
    return String(num).padStart(2, '0');
  }
</script>

<div class="flex flex-col gap-5">
  {#if treeError}
    <LoadErrorState
      variant="empty"
      title="Couldn't load folders"
      detail={treeError}
      retrying={treeLoading}
      onRetry={() => void loadTree()}
    />
  {:else if treeLoading}
    <SkeletonRegion label="Loading folders…">
      <div class="flex flex-col gap-4">
        <Skeleton class="h-4 w-44 rounded-full" />
        <div class="flex items-end justify-between gap-4">
          <div class="space-y-2">
            <Skeleton class="h-8 w-56 rounded-lg" />
            <Skeleton class="h-4 w-40 rounded-full" />
          </div>
          <div class="flex gap-2">
            <Skeleton class="h-10 w-32 rounded-full" />
            <Skeleton class="h-10 w-24 rounded-full" />
          </div>
        </div>
        <div class="border-border/60 border-b"></div>
        <div class="flex flex-col gap-2">
          {#each { length: 5 } as _, i (i)}
            <div class="flex items-center gap-3.5 py-2">
              <Skeleton class="size-10 shrink-0 rounded-lg" />
              <Skeleton class="h-4 w-48 rounded-full" />
            </div>
          {/each}
        </div>
      </div>
    </SkeletonRegion>
  {:else if !currentNode || (rootNode && rootNode.trackCount === 0)}
    <EmptyState
      icon={FolderOpen}
      title="No folders yet"
      hint="Once tracks are built into your destination library, your folder hierarchy will appear here."
    />
  {:else}
    <!-- Breadcrumbs + Sort bar -->
    <div class="flex flex-wrap items-center justify-between gap-3">
      <nav aria-label="Folder breadcrumb" class="flex min-w-0 flex-wrap items-center gap-1 text-sm">
        {#each breadcrumbs as crumb, i (crumb.path)}
          {@const isCurrent = i === breadcrumbs.length - 1}
          {#if i > 0}
            <ChevronRight class="text-muted-foreground-dim size-3.5 shrink-0" aria-hidden="true" />
          {/if}
          {#if isCurrent}
            <span aria-current="location" class="text-foreground truncate font-medium">
              {crumb.label}
            </span>
          {:else}
            <button
              type="button"
              onclick={() => openFolder(crumb.path)}
              class="text-muted-foreground hover:text-foreground focus-visible:ring-ring inline-flex min-h-8 items-center rounded-md px-1.5 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            >
              {crumb.label}
            </button>
          {/if}
        {/each}
      </nav>

      <LazyDropdownMenu>
        {#snippet trigger({ props })}
          <button
            {...props}
            type="button"
            aria-label={`Sort folders by ${FOLDER_SORT_LABELS[sort]}`}
            class="bg-secondary text-foreground hover:bg-secondary-hover focus-visible:ring-ring inline-flex min-h-9 shrink-0 items-center gap-1.5 rounded-full px-3 text-xs font-medium transition-colors focus-visible:ring-2 focus-visible:outline-hidden md:text-sm"
          >
            <ArrowUpDown class="text-muted-foreground size-3.5 shrink-0" aria-hidden="true" />
            <span>{FOLDER_SORT_LABELS[sort]}</span>
          </button>
        {/snippet}
        {#snippet content(DropdownMenu)}
          <DropdownMenu.Content align="end" class="w-48">
            <DropdownMenu.RadioGroup
              value={sort}
              onValueChange={(value) => {
                if (isFolderSort(value)) sort = value;
              }}
            >
              <DropdownMenu.GroupHeading
                class="text-muted-foreground px-2 py-1 text-xs font-medium"
              >
                Sort folders by
              </DropdownMenu.GroupHeading>
              {#each FOLDER_SORT_KEYS as key (key)}
                <DropdownMenu.RadioItem value={key}>
                  {FOLDER_SORT_LABELS[key]}
                </DropdownMenu.RadioItem>
              {/each}
            </DropdownMenu.RadioGroup>
          </DropdownMenu.Content>
        {/snippet}
      </LazyDropdownMenu>
    </div>

    <!-- Compact Folder Header -->
    <section class="flex flex-col justify-between gap-4 sm:flex-row sm:items-end">
      <div class="min-w-0">
        <h2 class="text-foreground truncate text-2xl font-bold tracking-tight sm:text-3xl">
          {currentNode.path
            ? cleanDisplayName(currentNode.name) || currentNode.name
            : 'All folders'}
        </h2>
        <p class="text-muted-foreground mt-1 text-sm tabular-nums">
          {formatFolderHeaderMeta(currentNode)}
        </p>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <Button
          variant="default"
          class="min-h-11 rounded-full px-5 font-semibold sm:min-h-10"
          disabled={currentNode.trackCount === 0 || actionPendingPath !== null}
          onclick={() => void runFolderPlayback(currentNode, 'play')}
        >
          <Play class="size-4" fill="currentColor" aria-hidden="true" />
          <span>Play folder</span>
        </Button>

        <Button
          variant="gray"
          class="min-h-11 rounded-full px-4 font-semibold sm:min-h-10"
          disabled={currentNode.trackCount === 0 || actionPendingPath !== null}
          onclick={() => void runFolderPlayback(currentNode, 'shuffle')}
        >
          <Shuffle class="size-4" aria-hidden="true" />
          <span>Shuffle</span>
        </Button>

        <LazyDropdownMenu>
          {#snippet trigger({ props })}
            <Button
              {...props}
              variant="gray"
              size="icon"
              class="size-11 rounded-full sm:size-10"
              aria-label="Queue folder options"
              title="Queue folder options"
              disabled={currentNode.trackCount === 0 || actionPendingPath !== null}
            >
              <ListPlus class="size-4" aria-hidden="true" />
            </Button>
          {/snippet}
          {#snippet content(DropdownMenu)}
            <DropdownMenu.Content align="end" class="w-48">
              <DropdownMenu.Item onSelect={() => void runFolderPlayback(currentNode, 'next')}>
                <ListStart /> Play next
              </DropdownMenu.Item>
              <DropdownMenu.Item onSelect={() => void runFolderPlayback(currentNode, 'queue')}>
                <ListPlus /> Add to queue
              </DropdownMenu.Item>
            </DropdownMenu.Content>
          {/snippet}
        </LazyDropdownMenu>
      </div>
    </section>

    <div class="border-border/60 border-b"></div>

    {#if
      query.trim() && visibleSubfolders.length === 0 && visibleTracks.length === 0 && !tracksLoading
    }
      <EmptyState
        role={null}
        icon={Search}
        title={`No folders or tracks matching “${query.trim()}”`}
        hint="Try another search term or clear the search filter."
        action={onClearSearch ? { label: 'Clear search', onclick: onClearSearch } : undefined}
      />
    {:else}
      <!-- Section 1: Subfolders -->
      {#if visibleSubfolders.length > 0}
        <section class="flex flex-col gap-2" aria-labelledby="folders-subfolders-heading">
          <h3 id="folders-subfolders-heading" class="text-foreground text-base font-semibold">
            Subfolders
          </h3>
          <ul class="divide-border/40 -mx-2 flex flex-col divide-y">
            {#each visibleSubfolders as folder (folder.path)}
              {@const folderLabel = cleanDisplayName(folder.name) || folder.name}
              {@const isNestedMatch =
                query.trim().length > 0 &&
                folder.path !== (effectivePath ? `${effectivePath}/${folder.name}` : folder.name)}
              <li
                class="group hover:bg-accent flex items-center justify-between gap-2 rounded-xl px-2 py-1.5 transition-colors"
              >
                <button
                  type="button"
                  onclick={() => openFolder(folder.path)}
                  class="focus-visible:ring-ring flex min-h-11 min-w-0 flex-1 items-center gap-3.5 rounded-lg py-1 text-left focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  <div
                    aria-hidden="true"
                    class="bg-secondary text-muted-foreground group-hover:text-foreground grid size-10 shrink-0 place-items-center rounded-lg transition-colors"
                  >
                    <Folder class="size-5" />
                  </div>
                  <div class="min-w-0 flex-1">
                    <p class="text-foreground truncate text-[0.9375rem] font-medium">
                      {folderLabel}
                    </p>
                    {#if isNestedMatch}
                      <p class="text-muted-foreground truncate text-xs">
                        {folder.path}
                      </p>
                    {/if}
                  </div>
                </button>

                <div class="flex shrink-0 items-center gap-1.5 sm:gap-3">
                  <div
                    class="hidden items-center gap-1 opacity-0 transition-opacity group-focus-within:opacity-100 group-hover:opacity-100 sm:flex"
                  >
                    <button
                      type="button"
                      aria-label={`Play ${folderLabel}`}
                      title={`Play ${folderLabel}`}
                      disabled={actionPendingPath !== null}
                      onclick={() => void runFolderPlayback(folder, 'play')}
                      class="hover:bg-secondary text-muted-foreground hover:text-primary focus-visible:ring-ring grid size-9 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                    >
                      <Play class="size-4 translate-x-px" fill="currentColor" aria-hidden="true" />
                    </button>
                    <button
                      type="button"
                      aria-label={`Shuffle ${folderLabel}`}
                      title={`Shuffle ${folderLabel}`}
                      disabled={actionPendingPath !== null}
                      onclick={() => void runFolderPlayback(folder, 'shuffle')}
                      class="hover:bg-secondary text-muted-foreground hover:text-foreground focus-visible:ring-ring grid size-9 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                    >
                      <Shuffle class="size-4" aria-hidden="true" />
                    </button>
                  </div>

                  <span class="text-muted-foreground text-xs tabular-nums sm:text-sm">
                    {formatSubfolderRowMeta(folder)}
                  </span>

                  <LazyDropdownMenu>
                    {#snippet trigger({ props })}
                      <Button
                        {...props}
                        variant="ghost"
                        size="icon"
                        aria-label={`More actions for ${folderLabel}`}
                        title={`More actions for ${folderLabel}`}
                        class="text-muted-foreground hover:text-foreground size-11 rounded-full sm:size-9"
                      >
                        <Ellipsis class="size-4" aria-hidden="true" />
                      </Button>
                    {/snippet}
                    {#snippet content(DropdownMenu)}
                      <DropdownMenu.Content align="end" class="w-48">
                        <DropdownMenu.Label class="truncate">{folderLabel}</DropdownMenu.Label>
                        <DropdownMenu.Item onSelect={() => void runFolderPlayback(folder, 'play')}>
                          <Play /> Play folder
                        </DropdownMenu.Item>
                        <DropdownMenu.Item
                          onSelect={() => void runFolderPlayback(folder, 'shuffle')}
                        >
                          <Shuffle /> Shuffle folder
                        </DropdownMenu.Item>
                        <DropdownMenu.Separator />
                        <DropdownMenu.Item onSelect={() => void runFolderPlayback(folder, 'next')}>
                          <ListStart /> Play next
                        </DropdownMenu.Item>
                        <DropdownMenu.Item onSelect={() => void runFolderPlayback(folder, 'queue')}>
                          <ListPlus /> Add to queue
                        </DropdownMenu.Item>
                        <DropdownMenu.Separator />
                        <DropdownMenu.Item onSelect={() => openFolder(folder.path)}>
                          <FolderOpen /> Open folder
                        </DropdownMenu.Item>
                      </DropdownMenu.Content>
                    {/snippet}
                  </LazyDropdownMenu>
                </div>
              </li>
            {/each}
          </ul>
        </section>
      {/if}

      <!-- Section 2: Tracks -->
      {#if tracksError}
        <LoadErrorState
          variant="empty"
          title="Couldn't load tracks in this folder"
          detail={tracksError}
          retrying={tracksLoading}
          onRetry={() => openFolder(effectivePath)}
        />
      {:else if tracksLoading}
        <section class="flex flex-col gap-2" aria-label="Loading tracks">
          <Skeleton class="h-5 w-20 rounded-full" />
          <div class="flex flex-col gap-1.5">
            {#each { length: 4 } as _, i (i)}
              <div class="flex items-center gap-3.5 py-2">
                <Skeleton class="size-10 shrink-0 rounded-lg" />
                <div class="flex flex-1 flex-col gap-1.5">
                  <Skeleton class="h-4 w-48 rounded-full" />
                  <Skeleton class="h-3 w-28 rounded-full" />
                </div>
              </div>
            {/each}
          </div>
        </section>
      {:else if visibleTracks.length > 0}
        <section class="flex flex-col gap-2" aria-labelledby="folders-tracks-heading">
          <h3 id="folders-tracks-heading" class="text-foreground text-base font-semibold">
            Tracks
          </h3>
          <ol class="-mx-2 flex flex-col gap-0.5">
            {#each visibleTracks as track, index (track.id)}
              {@const isCurrentTrack = playerStore.currentSong?.id === track.id}
              {@const badge = formatTrackBadge(track.extension)}
              <li
                class={cn(
                  'group flex min-h-14 items-center justify-between gap-2 rounded-xl px-2 py-1.5 transition-colors',
                  isCurrentTrack ? 'bg-accent' : 'hover:bg-accent'
                )}
              >
                <button
                  type="button"
                  onclick={() => playTrackAt(index)}
                  class="focus-visible:ring-ring flex min-h-11 min-w-0 flex-1 items-center gap-3 rounded-lg py-0.5 text-left focus-visible:ring-2 focus-visible:outline-hidden"
                >
                  <div class="flex w-6 shrink-0 items-center justify-center">
                    {#if isCurrentTrack}
                      <AudioLines class="text-primary size-4" aria-hidden="true" />
                      <span class="sr-only">Currently playing</span>
                    {:else}
                      <span class="text-muted-foreground text-xs tabular-nums">
                        {formatTrackIndex(index, track)}
                      </span>
                    {/if}
                  </div>

                  <Cover
                    artist={track.artist}
                    title={track.title}
                    coverUrl={coverUrlForFolderTrack(track)}
                    size={40}
                    corner={6}
                    class="shrink-0"
                  />

                  <div class="min-w-0 flex-1">
                    <p
                      class={cn(
                        'truncate text-sm',
                        isCurrentTrack
                          ? 'text-primary font-semibold'
                          : 'text-foreground font-medium'
                      )}
                    >
                      {track.title}
                    </p>
                    <p class="text-muted-foreground truncate text-xs">
                      {track.artist}
                    </p>
                  </div>
                </button>

                <div class="flex shrink-0 items-center gap-1.5 sm:gap-3">
                  {#if badge}
                    <span
                      class="bg-secondary text-muted-foreground text-caption-2 hidden rounded px-2 py-0.5 font-medium tracking-wide sm:inline-flex"
                    >
                      {badge}
                    </span>
                  {/if}

                  <div
                    class="hidden items-center gap-1 opacity-0 transition-opacity group-focus-within:opacity-100 group-hover:opacity-100 sm:flex"
                  >
                    <button
                      type="button"
                      aria-label={`Play ${track.title} next`}
                      title="Play next"
                      onclick={() => queueTrack(track, 'next')}
                      class="hover:bg-secondary text-muted-foreground hover:text-foreground focus-visible:ring-ring grid size-9 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                    >
                      <ListStart class="size-4" aria-hidden="true" />
                    </button>
                    <button
                      type="button"
                      aria-label={`Add ${track.title} to queue`}
                      title="Add to queue"
                      onclick={() => queueTrack(track, 'last')}
                      class="hover:bg-secondary text-muted-foreground hover:text-foreground focus-visible:ring-ring grid size-9 place-items-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                    >
                      <ListPlus class="size-4" aria-hidden="true" />
                    </button>
                  </div>

                  <span
                    class={cn(
                      'w-10 text-right text-xs tabular-nums sm:text-sm',
                      isCurrentTrack ? 'text-primary font-medium' : 'text-muted-foreground'
                    )}
                  >
                    {formatDuration(track.durationSeconds)}
                  </span>

                  <div class="sm:hidden">
                    <LazyDropdownMenu>
                      {#snippet trigger({ props })}
                        <Button
                          {...props}
                          variant="ghost"
                          size="icon"
                          aria-label={`More actions for ${track.title}`}
                          title={`More actions for ${track.title}`}
                          class="text-muted-foreground hover:text-foreground size-11 rounded-full"
                        >
                          <Ellipsis class="size-4" aria-hidden="true" />
                        </Button>
                      {/snippet}
                      {#snippet content(DropdownMenu)}
                        <DropdownMenu.Content align="end" class="w-48">
                          <DropdownMenu.Item onSelect={() => playTrackAt(index)}>
                            <Play /> Play
                          </DropdownMenu.Item>
                          <DropdownMenu.Item onSelect={() => queueTrack(track, 'next')}>
                            <ListStart /> Play next
                          </DropdownMenu.Item>
                          <DropdownMenu.Item onSelect={() => queueTrack(track, 'last')}>
                            <ListPlus /> Add to queue
                          </DropdownMenu.Item>
                        </DropdownMenu.Content>
                      {/snippet}
                    </LazyDropdownMenu>
                  </div>
                </div>
              </li>
            {/each}
          </ol>
        </section>
      {/if}
    {/if}
  {/if}
</div>

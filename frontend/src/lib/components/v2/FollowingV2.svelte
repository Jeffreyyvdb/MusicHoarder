<script lang="ts">
  import { onDestroy, untrack } from 'svelte';
  import { BellRing, Ellipsis, TriangleAlert, UserPlus } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { SearchField } from '#lib/components/ui/search-field/index.ts';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { StableLabel } from '#lib/components/ui/stable-label/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import {
    checkFollowedArtist,
    fetchFollowing,
    followArtist,
    getArtistImageUrl,
    searchCatalogArtists,
    unfollowArtist,
    updateFollow,
    type ArtistReleaseKind,
    type CatalogArtist,
    type FollowedArtist,
    type FollowingResponse
  } from '#lib/api-client.ts';
  import {
    ALL_KINDS,
    catalogArtistCaption,
    decisionLabel,
    followSummary,
    KIND_PLURAL,
    messageOf,
    releaseCaption,
    toggleReleaseKind
  } from '#lib/artist-discography.ts';
  import {
    createFollowingArtistSearchRunner,
    type FollowingArtistSearchError
  } from '#lib/components/v2/following-artist-search.ts';
  import { formatRelativeTime } from '#lib/formatters.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { scheduleUndoableToast, type UndoableToastHandle } from '#lib/undo-toast.ts';
  import { cn } from '#lib/utils.ts';

  // Following: the artists whose new releases MusicHoarder watches for, the releases it found, and a
  // catalog search to follow someone who is not in the library yet. Following from an artist's own
  // page is the usual way in; this is where they are all managed.

  let data = $state.raw<FollowingResponse | null>(null);
  let loading = $state(true);
  let loadError = $state<string | null>(null);
  let busy = $state.raw<ReadonlySet<number | string>>(new Set());

  async function load() {
    try {
      data = await fetchFollowing();
      loadError = null;
    } catch (err) {
      loadError = messageOf(err, 'Could not load the artists you follow.');
    } finally {
      loading = false;
    }
  }
  $effect(() => {
    void untrack(load);
  });

  async function withBusy(key: number | string, run: () => Promise<void>) {
    busy = new Set([...busy, key]);
    try {
      await run();
    } catch (err) {
      toast.error(messageOf(err, 'That did not work.'));
    } finally {
      busy = new Set([...busy].filter((k) => k !== key));
    }
  }

  // ── catalog search ────────────────────────────────────────────────────────
  let query = $state('');
  let results = $state.raw<CatalogArtist[]>([]);
  let searching = $state(false);
  let searchError = $state<FollowingArtistSearchError | null>(null);
  let searchAttempt = $state(0);

  const artistSearch = createFollowingArtistSearchRunner({
    search: (q, signal) => searchCatalogArtists(q, signal),
    onSearchingChange: (next) => {
      searching = next;
    },
    onResultsChange: (next) => {
      results = next;
    },
    onErrorChange: (next) => {
      searchError = next;
    },
    onAnnounce: (message, politeness) => {
      liveAnnouncer.announce(message, {
        politeness,
        channel: 'following-artist-search'
      });
    }
  });

  function retrySearch() {
    if (searching) return;
    searchAttempt += 1;
  }

  $effect(() => {
    const q = query;
    void searchAttempt;
    return artistSearch.schedule(q);
  });

  let pendingUnfollow = $state<ReadonlyMap<number, UndoableToastHandle>>(new Map());

  function setPendingUnfollow(id: number, handle: UndoableToastHandle | null) {
    const next = new Map(pendingUnfollow);
    if (handle) next.set(id, handle);
    else next.delete(id);
    pendingUnfollow = next;
  }

  // Leaving the page is leaving the Undo behind: what it announced as done is done.
  onDestroy(() => {
    for (const handle of pendingUnfollow.values()) handle.commit();
  });

  const visibleFollows = $derived((data?.follows ?? []).filter((f) => !pendingUnfollow.has(f.id)));
  const followedIds = $derived(new Set(visibleFollows.map((f) => f.deezerArtistId)));

  function follow(artist: CatalogArtist) {
    const pending = data?.follows.find(
      (f) => f.deezerArtistId === artist.id && pendingUnfollow.has(f.id)
    );
    if (pending) {
      pendingUnfollow.get(pending.id)?.undo();
      return;
    }
    void withBusy(artist.id, async () => {
      const created = await followArtist({ deezerArtistId: artist.id });
      toast.success(`Following ${created.name}`, {
        description:
          'What they have out now stays as it is; new releases are picked up from here on.'
      });
      await load();
    });
  }

  async function commitUnfollow(f: FollowedArtist) {
    try {
      await unfollowArtist(f.id);
      if (data) {
        data = { ...data, follows: data.follows.filter((x) => x.id !== f.id) };
      }
    } catch (err) {
      toast.error(`Couldn't unfollow ${f.name}`, {
        description: messageOf(err, 'That did not work.')
      });
    } finally {
      setPendingUnfollow(f.id, null);
    }
  }

  function unfollow(f: FollowedArtist) {
    if (pendingUnfollow.has(f.id)) return;
    const handle = scheduleUndoableToast({
      message: `Unfollowed ${f.name}`,
      description: followSummary(f.releaseKinds, f.autoDownload),
      onUndo: () => {
        setPendingUnfollow(f.id, null);
      },
      onCommit: () => {
        void commitUnfollow(f);
      }
    });
    setPendingUnfollow(f.id, handle);
  }

  function patch(
    f: FollowedArtist,
    input: { releaseKinds?: ArtistReleaseKind[]; autoDownload?: boolean }
  ) {
    void withBusy(f.id, async () => {
      const updated = await updateFollow(f.id, input);
      if (data) data = { ...data, follows: data.follows.map((x) => (x.id === f.id ? updated : x)) };
    });
  }

  function toggleKind(f: FollowedArtist, kind: ArtistReleaseKind, on: boolean) {
    const next = toggleReleaseKind(f.releaseKinds, kind, on);
    if (next) patch(f, { releaseKinds: next });
  }

  function checkNow(f: FollowedArtist) {
    void withBusy(f.id, async () => {
      const result = await checkFollowedArtist(f.id);
      if (result.idleReason === 'disabled') toast('The artist monitor is off on this server.');
      else if (result.newReleases > 0)
        toast.success(
          `${result.newReleases} new release${result.newReleases === 1 ? '' : 's'} from ${f.name}`
        );
      else toast(`Nothing new from ${f.name}`);
      await load();
    });
  }

  function artistHref(name: string): string {
    return `/library?artist=${encodeURIComponent(name)}`;
  }

  const followCount = $derived(visibleFollows.length);

  const meta = $derived(
    data ? `${followCount} artist${followCount === 1 ? '' : 's'}` : loading ? null : undefined
  );

  const FOLLOW_LABELS = ['Follow', 'Following'] as const;
</script>

{#snippet searchField()}
  <SearchField bind:value={query} label="Find an artist to follow" />
{/snippet}

<ScrollArea class="min-h-0 flex-1">
  <!-- The field looks artists up in the catalog; it never narrows the followed list, so shown equals total. -->
  <PageToolbarV2
    title="Following"
    {meta}
    metaFrom="lg"
    search={searchField}
    matches={{ shown: followCount, total: followCount }}
  />

  <div class="mx-auto flex w-full max-w-3xl flex-col gap-8 pt-2 pb-6 md:px-7 md:pt-4">
    {#if data && (!data.monitorEnabled || !data.downloadsEnabled)}
      <div class="bg-card mx-4 flex gap-3 rounded-xl p-4 md:mx-0" data-elevated="">
        <TriangleAlert class="text-warning-text mt-0.5 size-5 shrink-0" aria-hidden="true" />
        <p class="text-subheadline md:text-sm">
          {#if !data.monitorEnabled}
            Release monitoring is turned off on this server, so new releases aren’t being checked.
          {:else}
            Downloads are off on this server, so new releases are noticed and announced but not
            downloaded.
          {/if}
        </p>
      </div>
    {/if}

    {#if query.trim().length >= 2}
      <section aria-labelledby="following-search-heading">
        <h2 id="following-search-heading" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">
          Artists
        </h2>
        {#if searching && results.length === 0}
          <div class="flex justify-center py-8"><Spinner class="size-5" /></div>
        {:else if searchError}
          {#if searchError.retryable}
            <LoadErrorState
              variant="banner"
              title={searchError.message}
              retryLabel="Try again"
              retrying={searching}
              announce={false}
              onRetry={retrySearch}
            />
          {:else}
            <div
              role="alert"
              aria-live="off"
              class="bg-card mx-4 flex gap-3 rounded-xl p-4 md:mx-0"
              data-elevated=""
            >
              <TriangleAlert class="text-warning-text mt-0.5 size-5 shrink-0" aria-hidden="true" />
              <p class="text-subheadline md:text-sm">{searchError.message}</p>
            </div>
          {/if}
        {:else if results.length === 0}
          <p
            role="status"
            class="text-muted-foreground text-subheadline px-4 py-4 md:px-0 md:text-sm"
          >
            No artist called “{query.trim()}”.
          </p>
        {:else}
          <ul>
            {#each results as artist (artist.id)}
              {@const following = followedIds.has(artist.id)}
              <li class="flex min-h-16 items-center gap-3 px-4 md:rounded-lg md:px-2">
                <Cover
                  artist={artist.name ?? ''}
                  title={artist.name ?? ''}
                  coverUrl={artist.pictureUrl}
                  size={48}
                  corner={24}
                />
                <div class="min-w-0 flex-1">
                  <p class="text-body truncate md:text-sm md:font-medium">{artist.name}</p>
                  <p class="text-muted-foreground text-footnote md:text-xs">
                    {catalogArtistCaption(artist)}
                  </p>
                </div>
                <Button
                  variant="bordered"
                  class={cn(
                    'text-subheadline relative rounded-full px-4 font-semibold after:absolute after:inset-x-0 after:-inset-y-1.5 after:content-[""] disabled:opacity-60 aria-disabled:opacity-60 md:text-sm',
                    !following && 'hover:border-foreground'
                  )}
                  busy={busy.has(artist.id)}
                  disabled={following}
                  onclick={() => follow(artist)}
                >
                  <StableLabel
                    labels={FOLLOW_LABELS}
                    current={following ? 'Following' : 'Follow'}
                    class={busy.has(artist.id) ? 'opacity-0' : undefined}
                  />
                  {#if busy.has(artist.id)}<Spinner class="absolute inset-0 m-auto size-3.5" />{/if}
                </Button>
              </li>
            {/each}
          </ul>
        {/if}
      </section>
    {/if}

    {#if loading}
      <div class="flex justify-center py-16"><Spinner class="size-6" /></div>
    {:else if loadError}
      <LoadErrorState
        variant="empty"
        title="Couldn't load followed artists"
        detail={loadError}
        retrying={loading}
        announceChannel="following-load-error"
        onRetry={() => load()}
      />
    {:else if data && visibleFollows.length === 0}
      {#if query.trim().length < 2}
        <EmptyState
          icon={UserPlus}
          title="No artists followed yet"
          hint="Follow an artist from their page, or search for one above. Their next album downloads when it comes out."
        />
      {/if}
    {:else if data}
      {#if data.recent.length > 0}
        <section aria-labelledby="following-new-heading">
          <h2 id="following-new-heading" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">
            New releases
          </h2>
          <ul>
            {#each data.recent as release (release.id)}
              <li>
                <a
                  href={artistHref(release.artist)}
                  class="hover:bg-accent focus-visible:ring-ring flex min-h-16 items-center gap-3 px-4 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:rounded-lg md:px-2"
                >
                  <Cover
                    artist={release.artist}
                    title={release.title}
                    coverUrl={release.coverUrl}
                    size={48}
                    corner={6}
                  />
                  <div class="min-w-0 flex-1">
                    <p class="text-body truncate md:text-sm md:font-medium">{release.title}</p>
                    <p class="text-muted-foreground text-footnote truncate md:text-xs">
                      {release.artist} · {releaseCaption(release)}
                    </p>
                  </div>
                  <div class="flex shrink-0 flex-col items-end text-right">
                    <span class="text-footnote md:text-xs">{decisionLabel(release)}</span>
                    <span class="text-muted-foreground text-footnote md:text-xs">
                      {formatRelativeTime(release.decidedAtUtc)}
                    </span>
                  </div>
                </a>
              </li>
            {/each}
          </ul>
        </section>
      {/if}

      <section aria-labelledby="following-artists-heading">
        <h2 id="following-artists-heading" class="text-title-2 mb-1 px-4 md:px-0 md:text-lg">
          Artists you follow
        </h2>
        <ul>
          {#each visibleFollows as f (f.id)}
            <li class="flex min-h-[72px] items-center gap-1 pr-1 md:rounded-lg">
              <a
                href={artistHref(f.name)}
                class="hover:bg-accent focus-visible:ring-ring flex min-h-[72px] min-w-0 flex-1 items-center gap-3 pl-4 focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset md:rounded-lg md:pl-2"
              >
                <Cover
                  artist={f.name}
                  title={f.name}
                  coverUrl={getArtistImageUrl(f.name)}
                  fallbackUrl={f.pictureUrl}
                  size={56}
                  corner={28}
                />
                <div class="min-w-0 flex-1">
                  <p class="text-body truncate md:text-sm md:font-medium">{f.name}</p>
                  <p class="text-muted-foreground text-footnote truncate md:text-xs">
                    {followSummary(f.releaseKinds, f.autoDownload)}
                  </p>
                  <p class="text-muted-foreground text-footnote truncate md:text-xs">
                    {#if f.lastError}
                      <span class="text-warning-text">{f.lastError}</span>
                    {:else if f.lastCheckedAtUtc}
                      Checked {formatRelativeTime(f.lastCheckedAtUtc)}{f.newReleaseCount > 0
                        ? ` · ${f.newReleaseCount} new since you followed`
                        : ''}
                    {:else}
                      Not checked yet
                    {/if}
                  </p>
                </div>
              </a>
              {#if busy.has(f.id)}
                <span class="grid size-11 place-items-center"><Spinner class="size-4" /></span>
              {:else}
                <LazyDropdownMenu>
                  {#snippet trigger({ props })}
                    <Button
                      {...props}
                      variant="ghost"
                      size="icon"
                      class="size-11 rounded-full"
                      aria-label={`Settings for ${f.name}`}
                    >
                      <Ellipsis class="size-5" />
                    </Button>
                  {/snippet}
                  {#snippet content(DropdownMenu)}
                    <DropdownMenu.Content align="end" class="w-60">
                      <DropdownMenu.Label>New releases</DropdownMenu.Label>
                      {#each ALL_KINDS as kind (kind)}
                        <DropdownMenu.CheckboxItem
                          checked={f.releaseKinds.includes(kind)}
                          onCheckedChange={(v) => toggleKind(f, kind, v)}
                        >
                          {KIND_PLURAL[kind]}
                        </DropdownMenu.CheckboxItem>
                      {/each}
                      <DropdownMenu.Separator />
                      <DropdownMenu.CheckboxItem
                        checked={f.autoDownload}
                        onCheckedChange={(v) => patch(f, { autoDownload: v })}
                      >
                        Download automatically
                      </DropdownMenu.CheckboxItem>
                      <DropdownMenu.Separator />
                      <DropdownMenu.Item onclick={() => checkNow(f)}>
                        <BellRing /> Check for new releases now
                      </DropdownMenu.Item>
                      <DropdownMenu.Item variant="destructive" onclick={() => unfollow(f)}>
                        Unfollow
                      </DropdownMenu.Item>
                    </DropdownMenu.Content>
                  {/snippet}
                </LazyDropdownMenu>
              {/if}
            </li>
          {/each}
        </ul>
      </section>
    {/if}
  </div>
</ScrollArea>

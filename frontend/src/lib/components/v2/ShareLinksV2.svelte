<script lang="ts">
  import { Link2, ListMusic, RefreshCw } from '@lucide/svelte';
  import { page } from '$app/state';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import ShareLinkDetail from '#lib/components/shares/ShareLinkDetail.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { tabpanelProps } from '#lib/components/ui/segmented-control/index.ts';
  import { Skeleton, SkeletonRegion } from '#lib/components/ui/skeleton/index.ts';
  import {
    ApiError,
    fetchShareStatsList,
    getSongCoverUrl,
    type ShareStatsRow
  } from '#lib/api-client.ts';
  import { formatRelativeTime } from '#lib/formatters.ts';
  import { replaceUrl } from '#lib/navigation/replace-url.ts';
  import {
    countLabel,
    isExpired,
    isRevoked,
    shareDetailId,
    shareKindLine,
    shareListHref,
    shareListView,
    shareTitle,
    type ShareListView
  } from '#lib/share-stats.ts';
  import { cn } from '#lib/utils.ts';

  // Every public link made with "Share link…", with how often each was opened — the page that
  // answers "did anyone click the link I posted?", and the one place a link can be revoked.
  //
  // A drill-down at every width, like a Settings list: the rows push /shares?link=<id>, whose nav
  // bar goes Back to the list it came from. Active, Expired and Revoked are three lists behind one
  // segmented control (?view=expired, ?view=revoked), so expired and revoked links' numbers stay
  // findable after they stop working.

  const detailId = $derived(shareDetailId(page.url));
  const view = $derived(shareListView(page.url));

  let rows = $state<ShareStatsRow[]>([]);
  let loading = $state(true);
  let loaded = $state(false);
  let error = $state<string | null>(null);
  /** The endpoint is admin-only, and it refused this session. */
  let forbidden = $state(false);

  async function load() {
    loading = true;
    try {
      rows = await fetchShareStatsList();
      error = null;
      forbidden = false;
      loaded = true;
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        forbidden = true;
        rows = [];
        error = null;
        loaded = false;
      } else {
        error = e instanceof Error ? e.message : 'Failed to load share links';
      }
    } finally {
      loading = false;
    }
  }

  $effect(() => {
    void load();
  });

  const active = $derived(rows.filter((r) => !isRevoked(r) && !isExpired(r)));
  const expired = $derived(rows.filter((r) => !isRevoked(r) && isExpired(r)));
  const revoked = $derived(rows.filter(isRevoked));
  const shown = $derived(view === 'revoked' ? revoked : view === 'expired' ? expired : active);
  const activeOpens = $derived(active.reduce((sum, r) => sum + r.views, 0));

  const headerMeta = $derived.by(() => {
    if (forbidden) return undefined;
    if (!loaded) return error ? undefined : null;
    if (view === 'revoked') return countLabel(revoked.length, 'revoked link', 'revoked links');
    if (view === 'expired') return countLabel(expired.length, 'expired link', 'expired links');
    return `${countLabel(active.length, 'active link', 'active links')} · ${countLabel(activeOpens, 'open', 'opens')}`;
  });

  const tabs = $derived([
    { id: 'active', label: 'Active', count: loaded ? active.length : null },
    { id: 'expired', label: 'Expired', count: loaded ? expired.length : null },
    { id: 'revoked', label: 'Revoked', count: loaded ? revoked.length : null }
  ]);

  const backLabel = $derived(
    view === 'expired' ? 'Expired' : view === 'revoked' ? 'Revoked' : 'Share links'
  );

  function selectView(id: string) {
    void replaceUrl(shareListHref(id as ShareListView));
  }

  function rowHref(row: ShareStatsRow): string {
    const params = new URLSearchParams({ link: String(row.id) });
    if (view !== 'active') params.set('view', view);
    return `/shares?${params}`;
  }

  const tabIdPrefix = $props.id();

  function rowSublabel(row: ShareStatsRow): string {
    const kind = shareKindLine(row);
    if (row.revokedAtUtc) return `${kind} · revoked ${formatRelativeTime(row.revokedAtUtc)}`;
    if (row.expiresAtUtc && isExpired(row)) {
      return `${kind} · expired ${formatRelativeTime(row.expiresAtUtc)}`;
    }
    if (row.lastViewedAtUtc) return `${kind} · opened ${formatRelativeTime(row.lastViewedAtUtc)}`;
    return `${kind} · shared ${formatRelativeTime(row.createdAtUtc)}`;
  }
</script>

<div class="bg-background-grouped flex min-h-0 flex-1 flex-col">
  {#if detailId != null}
    {#key detailId}
      <ScrollArea class="min-h-0 flex-1">
        <ShareLinkDetail
          id={detailId}
          back={{ label: backLabel, href: shareListHref(view) }}
          onchange={load}
        />
      </ScrollArea>
    {/key}
  {:else}
    <ScrollArea class="min-h-0 flex-1">
      <PageToolbarV2
        title="Share links"
        meta={headerMeta}
        tabs={forbidden ? undefined : tabs}
        activeTab={view}
        onselectTab={selectView}
        {tabIdPrefix}
        grouped
      >
        {#snippet actions()}
          <Button variant="gray" class="rounded-full" onclick={load} disabled={loading}>
            <RefreshCw class={cn(loading && 'animate-spin')} aria-hidden="true" />
            <span class="max-md:sr-only">Refresh</span>
          </Button>
        {/snippet}
      </PageToolbarV2>

      <div
        {...!forbidden ? tabpanelProps(tabIdPrefix, view) : {}}
        class="mx-auto flex w-full max-w-3xl flex-col gap-7 pt-2 pb-8 md:gap-6 md:px-7 md:pt-6"
      >
        {#if forbidden}
          <div class="mx-auto max-w-md px-6 py-14 text-center">
            <p class="text-headline md:text-sm md:font-medium">
              Share links are for administrators
            </p>
            <p class="text-callout text-muted-foreground mt-1 md:text-sm">
              This page lists the public links an administrator has made to songs and albums, and
              how often each was opened.
            </p>
          </div>
        {:else if error && !loaded}
          <LoadErrorState
            variant="row"
            title="Couldn't load share links"
            detail={error}
            onRetry={load}
            retrying={loading}
          />
        {:else if !loaded}
          <SkeletonRegion label="Loading share links…">
            <GroupedList.Section>
              {#each Array(4) as _, i (i)}
                <div class="flex items-center gap-3 px-4 py-2.5">
                  <Skeleton class="size-11 shrink-0 rounded-md" />
                  <div class="min-w-0 flex-1 space-y-1.5">
                    <Skeleton class="h-4 w-1/2" />
                    <Skeleton class="h-3 w-2/3" />
                  </div>
                  <Skeleton class="h-4 w-14 shrink-0" />
                </div>
              {/each}
            </GroupedList.Section>
          </SkeletonRegion>
        {:else}
          {#if error}
            <LoadErrorState
              variant="banner"
              title="Couldn't refresh share links"
              detail={error}
              onRetry={load}
              retrying={loading}
            />
          {/if}
          {#if shown.length === 0}
            {#if view === 'revoked'}
              <EmptyState
                icon={Link2}
                title="No revoked links"
                hint="A link you revoke stops working, but its numbers stay listed here."
              />
            {:else if view === 'expired'}
              <EmptyState
                icon={Link2}
                title="No expired links"
                hint="Links that pass their expiration date stop working, but their numbers stay listed here."
              />
            {:else}
              <EmptyState
                icon={Link2}
                title="No share links yet"
                hint="Pick Share link… on a song or an album to make one. This page counts how often each is opened and played."
              />
            {/if}
          {:else}
            <GroupedList.Section
              footer={
                view === 'active'
                  ? 'An open is one visit to the link’s page: link previews, bots and your own visits aren’t counted, and a reload within 30 minutes counts once.'
                  : undefined
              }
            >
              {#each shown as row (row.id)}
                <GroupedList.Row
                  href={rowHref(row)}
                  label={shareTitle(row)}
                  sublabel={rowSublabel(row)}
                  value={countLabel(row.views, 'open', 'opens')}
                  chevron
                >
                  {#snippet leading()}
                    {#if row.songId != null}
                      <Cover
                        artist={row.artist ?? ''}
                        title={shareTitle(row)}
                        coverUrl={getSongCoverUrl(row.songId)}
                        size={44}
                        corner={6}
                        dprCap={3}
                      />
                    {:else}
                      <span
                        class="bg-muted text-muted-foreground grid size-11 place-items-center rounded-md"
                      >
                        <ListMusic class="size-5" aria-hidden="true" />
                      </span>
                    {/if}
                  {/snippet}
                </GroupedList.Row>
              {/each}
            </GroupedList.Section>
          {/if}
        {/if}
      </div>
    </ScrollArea>
  {/if}
</div>

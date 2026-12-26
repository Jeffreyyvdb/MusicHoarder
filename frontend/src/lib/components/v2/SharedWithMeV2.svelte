<script lang="ts">
  import { ChevronRight, UsersRound } from '@lucide/svelte';
  import ChatAvatar from '#lib/components/chat/ChatAvatar.svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import LibraryLoadErrorV2 from '#lib/components/v2/LibraryLoadErrorV2.svelte';
  import PageToolbarV2 from '#lib/components/v2/PageToolbarV2.svelte';
  import { formatCount } from '#lib/formatters.ts';
  import { useSongsStoreLifecycle } from '#lib/library/library-route.svelte.ts';
  import { sharedTracksHref, summarizeSharedLibraries } from '#lib/shared-with-me.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';

  useSongsStoreLifecycle();

  const libraries = $derived(
    summarizeSharedLibraries(songsStore.grantors, songsStore.builtSongs, songsStore.albums)
  );
  const meta = $derived(
    !songsStore.loaded
      ? null
      : libraries.length === 0
        ? undefined
        : `${libraries.length.toLocaleString()} ${libraries.length === 1 ? 'person' : 'people'}`
  );
</script>

{#if songsStore.error && songsStore.songs.length === 0}
  <LibraryLoadErrorV2
    title="Shared with me"
    retrying={songsStore.isLoading}
    onRetry={() => void songsStore.loadSongs()}
  />
{:else}
  <ScrollArea class="min-h-0 flex-1">
    <PageToolbarV2 title="Shared with me" {meta} />
    {#if !songsStore.loaded}
      <p
        role="status"
        class="text-muted-foreground text-subheadline flex justify-center py-24 md:text-sm"
      >
        Loading shared music…
      </p>
    {:else if libraries.length === 0}
      <EmptyState
        icon={UsersRound}
        title="Nothing shared with you yet"
        hint="When someone shares their library, an artist or an album with you, they show up here."
        action={{ label: 'Open Your Library', href: '/library' }}
      />
    {:else}
      <ul class="flex flex-col px-2 pt-1 pb-6 md:px-5 md:pt-3">
        {#each libraries as { grantor, albumCount, trackCount } (grantor.userId)}
          {@const name = grantor.displayName?.trim() ?? ''}
          <li>
            <a
              href={sharedTracksHref(grantor.userId)}
              class="hover:bg-accent active:bg-accent focus-visible:ring-ring flex items-center gap-3.5 rounded-xl p-2 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
            >
              <ChatAvatar person={{ id: grantor.userId, name }} size={56} />
              <span class="min-w-0 flex-1">
                <span class="text-body block truncate font-medium">{name || 'Someone'}</span>
                <span class="text-footnote text-muted-foreground md:text-nav mt-0.5 block truncate">
                  {formatCount(trackCount, 'track')} · {formatCount(albumCount, 'album')}
                </span>
              </span>
              <ChevronRight class="text-muted-foreground size-4 shrink-0" aria-hidden="true" />
            </a>
          </li>
        {/each}
      </ul>
    {/if}
  </ScrollArea>
{/if}

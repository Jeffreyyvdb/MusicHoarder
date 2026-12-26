<script lang="ts">
  import { ArrowUpDown } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import UnreleasedFilterMenuItem from '#lib/components/v2/UnreleasedFilterMenuItem.svelte';
  import { ALBUM_SORT_OPTIONS, isAlbumSortKey, type AlbumSortKey } from '#lib/api/album-order.ts';
  import type { AudioFormatFilter } from '#lib/api/songs.ts';

  type Props = {
    albumSort: AlbumSortKey;
    onAlbumSortChange: (sort: AlbumSortKey) => void;
    canFilterUnreleased: boolean;
    unreleasedOnly: boolean;
    onUnreleasedOnlyChange: (value: boolean) => void;
    unreleasedDetail: string;
    unreleasedCount: number;
    formatFilter?: AudioFormatFilter | null;
    onFormatFilterChange?: (format: AudioFormatFilter | null) => void;
    genreFilter?: string | null;
    availableGenres?: readonly { key: string; label: string }[];
    onGenreFilterChange?: (genre: string | null) => void;
    decadeFilter?: string | null;
    availableDecades?: readonly { key: string; label: string }[];
    onDecadeFilterChange?: (decade: string | null) => void;
    triggerRef?: HTMLElement | null;
  };

  let {
    albumSort,
    onAlbumSortChange,
    canFilterUnreleased,
    unreleasedOnly,
    onUnreleasedOnlyChange,
    unreleasedDetail,
    unreleasedCount,
    formatFilter = null,
    onFormatFilterChange,
    genreFilter = null,
    availableGenres = [],
    onGenreFilterChange,
    decadeFilter = null,
    availableDecades = [],
    onDecadeFilterChange,
    triggerRef = $bindable<HTMLElement | null>(null)
  }: Props = $props();

  const formatValue = $derived(formatFilter ?? 'all');
  const genreValue = $derived(genreFilter ?? 'all');
  const decadeValue = $derived(decadeFilter ?? 'all');
</script>

<LazyDropdownMenu bind:triggerRef>
  {#snippet trigger({ props })}
    <Button
      {...props}
      variant="ghost"
      size="icon"
      aria-label="Sort and filter"
      title="Sort and filter"
    >
      <ArrowUpDown />
    </Button>
  {/snippet}
  {#snippet content(DropdownMenu)}
    <DropdownMenu.Content align="end" class="w-64 pointer-coarse:w-72">
      <DropdownMenu.RadioGroup
        value={albumSort}
        onValueChange={(v) => {
          if (isAlbumSortKey(v)) onAlbumSortChange(v);
        }}
      >
        <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
          Sort by
        </DropdownMenu.GroupHeading>
        {#each ALBUM_SORT_OPTIONS as option (option.key)}
          <DropdownMenu.RadioItem value={option.key}>{option.label}</DropdownMenu.RadioItem>
        {/each}
      </DropdownMenu.RadioGroup>
      {#if onFormatFilterChange}
        <DropdownMenu.Separator />
        <DropdownMenu.RadioGroup
          value={formatValue}
          onValueChange={(v) => {
            if (v === 'lossless' || v === 'lossy') onFormatFilterChange(v);
            else onFormatFilterChange(null);
          }}
        >
          <DropdownMenu.GroupHeading class="text-muted-foreground px-2 py-1 text-xs font-medium">
            Audio format
          </DropdownMenu.GroupHeading>
          <DropdownMenu.RadioItem value="all">All formats</DropdownMenu.RadioItem>
          <DropdownMenu.RadioItem value="lossless">Lossless</DropdownMenu.RadioItem>
          <DropdownMenu.RadioItem value="lossy">Lossy</DropdownMenu.RadioItem>
        </DropdownMenu.RadioGroup>
      {/if}
      {#if onGenreFilterChange && availableGenres.length > 0}
        <DropdownMenu.Separator />
        <DropdownMenu.Sub>
          <DropdownMenu.SubTrigger>
            <span class="flex min-w-0 flex-1 flex-col">
              <span>Genre</span>
              {#if genreFilter}
                <span class="text-muted-foreground text-footnote truncate">{genreFilter}</span>
              {/if}
            </span>
          </DropdownMenu.SubTrigger>
          <DropdownMenu.SubContent class="max-h-[min(60svh,28rem)] overflow-y-auto">
            <DropdownMenu.RadioGroup
              value={genreValue}
              onValueChange={(v) => onGenreFilterChange(v === 'all' ? null : v)}
            >
              <DropdownMenu.RadioItem value="all">All genres</DropdownMenu.RadioItem>
              {#each availableGenres as genre (genre.key)}
                <DropdownMenu.RadioItem value={genre.key}>{genre.label}</DropdownMenu.RadioItem>
              {/each}
            </DropdownMenu.RadioGroup>
          </DropdownMenu.SubContent>
        </DropdownMenu.Sub>
      {/if}
      {#if onDecadeFilterChange && availableDecades.length > 0}
        <DropdownMenu.Sub>
          <DropdownMenu.SubTrigger>
            <span class="flex min-w-0 flex-1 flex-col">
              <span>Decade</span>
              {#if decadeFilter}
                <span class="text-muted-foreground text-footnote truncate">
                  {decadeFilter === 'unknown' ? 'Unknown' : decadeFilter}
                </span>
              {/if}
            </span>
          </DropdownMenu.SubTrigger>
          <DropdownMenu.SubContent class="max-h-[min(60svh,28rem)] overflow-y-auto">
            <DropdownMenu.RadioGroup
              value={decadeValue}
              onValueChange={(v) => onDecadeFilterChange(v === 'all' ? null : v)}
            >
              <DropdownMenu.RadioItem value="all">All decades</DropdownMenu.RadioItem>
              {#each availableDecades as decade (decade.key)}
                <DropdownMenu.RadioItem value={decade.key}>{decade.label}</DropdownMenu.RadioItem>
              {/each}
            </DropdownMenu.RadioGroup>
          </DropdownMenu.SubContent>
        </DropdownMenu.Sub>
      {/if}
      <UnreleasedFilterMenuItem
        {DropdownMenu}
        canFilter={canFilterUnreleased}
        checked={unreleasedOnly}
        detail={unreleasedDetail}
        count={unreleasedCount}
        onCheckedChange={onUnreleasedOnlyChange}
        separator
      />
    </DropdownMenu.Content>
  {/snippet}
</LazyDropdownMenu>

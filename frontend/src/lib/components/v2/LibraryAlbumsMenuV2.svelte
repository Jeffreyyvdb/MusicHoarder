<script lang="ts">
  import { ArrowUpDown } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import UnreleasedFilterMenuItem from '#lib/components/v2/UnreleasedFilterMenuItem.svelte';
  import { ALBUM_SORT_OPTIONS, isAlbumSortKey, type AlbumSortKey } from '#lib/api/album-order.ts';

  type Props = {
    albumSort: AlbumSortKey;
    onAlbumSortChange: (sort: AlbumSortKey) => void;
    canFilterUnreleased: boolean;
    unreleasedOnly: boolean;
    onUnreleasedOnlyChange: (value: boolean) => void;
    unreleasedDetail: string;
    unreleasedCount: number;
  };

  const {
    albumSort,
    onAlbumSortChange,
    canFilterUnreleased,
    unreleasedOnly,
    onUnreleasedOnlyChange,
    unreleasedDetail,
    unreleasedCount
  }: Props = $props();
</script>

<LazyDropdownMenu>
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

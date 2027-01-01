<script lang="ts">
  import { Search } from '@lucide/svelte';
  import { EmptyState } from '#lib/components/ui/empty-state/index.ts';

  type Props = {
    query: string;
    filtersActive: boolean;
    onClearFilters: () => void;
    onClearSearch: () => void;
    showSecondaryClearSearch?: boolean;
  };

  const {
    query,
    filtersActive,
    onClearFilters,
    onClearSearch,
    showSecondaryClearSearch = false
  }: Props = $props();

  const trimmedQuery = $derived(query.trim());
</script>

<EmptyState
  role={null}
  icon={Search}
  title={`No results for “${trimmedQuery}”`}
  hint={
    filtersActive
      ? 'Nothing matches both the search and the filters.'
      : 'Check the spelling or try another search.'
  }
  action={
    filtersActive
      ? { label: 'Clear filters', onclick: onClearFilters }
      : { label: 'Clear search', onclick: onClearSearch }
  }
  secondaryActions={
    filtersActive && showSecondaryClearSearch
      ? [{ label: 'Clear search', onclick: onClearSearch }]
      : undefined
  }
/>

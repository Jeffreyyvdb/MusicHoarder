<script lang="ts">
  import type { DropdownMenuModule } from '#lib/components/ui/dropdown-menu/lazy-dropdown-menu.ts';

  type Props = {
    DropdownMenu: DropdownMenuModule;
    canFilter: boolean;
    checked: boolean;
    detail: string;
    count: number;
    onCheckedChange: (checked: boolean) => void;
    separator?: boolean;
  };

  const {
    DropdownMenu,
    canFilter,
    checked,
    detail,
    count,
    onCheckedChange,
    separator = false
  }: Props = $props();
</script>

{#if canFilter}
  {#if separator}
    <DropdownMenu.Separator />
  {/if}
  <!-- The two confidence tiers used to live in a hover tooltip; they are a resting footnote now. -->
  <DropdownMenu.CheckboxItem {checked} {onCheckedChange} closeOnSelect={false}>
    <span class="flex min-w-0 flex-1 flex-col">
      <span>Unreleased only</span>
      <span class="text-muted-foreground pointer-coarse:text-footnote text-xs">{detail}</span>
    </span>
    <span class="text-muted-foreground tabular-nums">{count.toLocaleString()}</span>
  </DropdownMenu.CheckboxItem>
{/if}

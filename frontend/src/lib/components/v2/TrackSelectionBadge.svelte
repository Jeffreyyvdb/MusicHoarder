<script lang="ts">
  import { SelectionCheckbox } from '#lib/components/ui/selection-checkbox/index.ts';

  // Non-interactive compact row selection indicator rendered inside `<button data-row-main="">`.
  type Props = {
    checked: boolean;
  };
  const { checked }: Props = $props();
</script>

<SelectionCheckbox variant="circular" {checked} />

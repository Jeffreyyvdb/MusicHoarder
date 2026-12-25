<script lang="ts">
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';

  let { busy = false, disabled = false }: { busy?: boolean; disabled?: boolean } = $props();
</script>

<AlertDialog.Root open={true}>
  <AlertDialog.Action {busy} {disabled}>Confirm</AlertDialog.Action>
</AlertDialog.Root>

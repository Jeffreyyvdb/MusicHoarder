<script lang="ts">
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import type { PipelineConfirmController } from './pipeline-controls.svelte.ts';

  let { confirm }: { confirm: PipelineConfirmController } = $props();
</script>

<AlertDialog.Root bind:open={confirm.open}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>{confirm.copy.title}</AlertDialog.Title>
      <AlertDialog.Description>{confirm.copy.description}</AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={confirm.confirmAction}
        >{confirm.copy.action}</AlertDialog.Action
      >
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

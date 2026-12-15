<script lang="ts">
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { cn } from '#lib/utils.ts';

  /**
   * A choice opened from inside Now Playing, laid out as an iOS action sheet: the title and what
   * will happen, the actions, then Cancel on its own at the bottom (action-sheets.md: "Place the
   * Cancel button at the bottom"), where the thumb already is. Nested, so it opens over the
   * overlay's z-60, and in its dark media appearance. An AlertDialog would stack above it too
   * (z-80), but a centred alert is iOS's form for a warning, not for confirming an action picked
   * from a menu, and it would drop the media appearance.
   */
  type Props = {
    open: boolean;
    title: string;
    description?: string;
    actions: {
      /** E.g. "Reset metadata". */
      label: string;
      onAction: (() => void) | (() => Promise<boolean | undefined>) | (() => Promise<void>);
      /** Red: the action cannot be undone. */
      destructive?: boolean;
    }[];
  };
  let { open = $bindable(false), title, description, actions }: Props = $props();
  let pending = $state(false);

  function runAction(action: Props['actions'][number]) {
    if (pending) return;
    let result: unknown;
    try {
      result = action.onAction();
    } catch {
      return;
    }
    if (result && typeof (result as PromiseLike<unknown>).then === 'function') {
      pending = true;
      void Promise.resolve(result).then(
        (value) => {
          pending = false;
          if (value !== false) open = false;
        },
        () => {
          pending = false;
        }
      );
      return;
    }
    if (result !== false) open = false;
  }
</script>

<!-- showClose off: Cancel is the way out, at the bottom; a desktop X beside it would be a second. -->
<BottomSheet.Root
  bind:open
  nested
  showClose={false}
  class={mediaAppearance()}
  {title}
  {description}
>
  <div class="flex flex-col gap-3">
    <GroupedList.Section>
      {#each actions as action (action.label)}
        <GroupedList.Row busy={pending} onclick={() => runAction(action)}>
          <span
            class={cn(
              'text-body text-center md:text-sm',
              action.destructive ? 'text-destructive-text' : 'text-primary'
            )}
          >
            {action.label}
          </span>
        </GroupedList.Row>
      {/each}
    </GroupedList.Section>
    <GroupedList.Section>
      <GroupedList.Row onclick={() => (open = false)}>
        <span class="text-body text-primary text-center font-semibold md:text-sm">Cancel</span>
      </GroupedList.Row>
    </GroupedList.Section>
  </div>
</BottomSheet.Root>

<script lang="ts">
  import { Loader2 } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import { cn } from '#lib/utils.ts';

  type Props = {
    message: string;
    retrying?: boolean;
    onretry: () => void | Promise<void>;
    ondismiss: () => void;
    class?: string;
  };

  const { message, retrying = false, onretry, ondismiss, class: className }: Props = $props();
</script>

<div
  role="alert"
  class={cn(
    'bg-destructive/10 text-destructive-text text-subheadline flex items-center gap-2 rounded-xl py-1.5 pr-1.5 pl-4 md:rounded-lg md:text-sm',
    className
  )}
>
  <span class="min-w-0 flex-1">{message}</span>
  <div class="flex shrink-0 items-center gap-1">
    <Button
      variant="ghost"
      class="text-destructive-text h-11 shrink-0 rounded-full px-3 md:h-7 md:rounded-md md:px-2.5"
      busy={retrying}
      onclick={() => void onretry()}
    >
      {#if retrying}
        <Loader2 class="size-4 animate-spin md:size-3.5" aria-hidden="true" />
      {/if}
      Retry
    </Button>
    <Button
      variant="ghost"
      class="text-destructive-text h-11 shrink-0 rounded-full px-3 md:h-7 md:rounded-md md:px-2.5"
      onclick={ondismiss}
    >
      Dismiss
    </Button>
  </div>
</div>

<script lang="ts">
  import { untrack, type Component } from 'svelte';
  import { toast } from 'svelte-sonner';

  /**
   * Loads an interaction-gated overlay component on first activation so its chunk stays out of the
   * initial `(app)` layout graph. Once loaded, the component stays mounted by default so `bits-ui`
   * close transitions, focus restoration, and inert-app cleanup run cleanly and later opens are
   * instant. On a failed dynamic import (offline or stale chunk hash after a deploy), the latch is
   * left open so the caller can reset its open flag and the user can retry.
   */
  type Props = {
    active: boolean;
    load: () => Promise<{ default: Component }>;
    keepMounted?: boolean;
    onError?: (err: unknown) => void;
    errorMessage?: string | null;
  };

  const {
    active,
    load,
    keepMounted = true,
    onError,
    errorMessage = "Couldn't load that view. Check your connection and try again."
  }: Props = $props();

  let Loaded = $state.raw<Component | null>(null);
  let loading = false;
  let destroyed = false;

  $effect(() => () => {
    destroyed = true;
  });

  $effect(() => {
    if (!active || Loaded || loading) return;
    loading = true;
    void untrack(() => load())
      .then((mod) => {
        if (!destroyed) Loaded = mod.default;
      })
      .catch((err) => {
        if (destroyed) return;
        onError?.(err);
        if (errorMessage) toast.error(errorMessage);
      })
      .finally(() => {
        loading = false;
      });
  });
</script>

{#if Loaded && (keepMounted || active)}
  <Loaded />
{/if}

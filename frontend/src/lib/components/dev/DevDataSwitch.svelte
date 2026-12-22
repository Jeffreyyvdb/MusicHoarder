<script lang="ts">
  // Dev-only: switches the library the proxy serves (#lib/server/dev-data) between the real data
  // and the stress sets. Mounted by the root layout under `dev`, never in a build.
  import { onMount } from 'svelte';

  const SETS = [
    ['demo', 'Demo data'],
    ['worst', 'Worst case'],
    ['empty', 'Empty'],
    ['one', 'One'],
    ['huge', '3,000 rows']
  ] as const;
  type Set = (typeof SETS)[number][0];

  let active = $state<Set>('demo');
  let hidden = $state(false);

  function cookieValue(): Set {
    const match = /(?:^|;\s*)mh-dev-data=([a-z]+)/.exec(document.cookie);
    return (SETS.find(([id]) => id === match?.[1])?.[0] ?? 'demo') as Set;
  }

  function choose(id: Set): void {
    document.cookie = `mh-dev-data=${id}; path=/; samesite=lax`;
    const url = new URL(location.href);
    if (id === 'demo') url.searchParams.delete('data');
    else url.searchParams.set('data', id);
    location.assign(url);
  }

  onMount(() => {
    const fromUrl = new URL(location.href).searchParams.get('data');
    hidden = new URL(location.href).searchParams.has('nodevdata');
    active = cookieValue();
    if (fromUrl && fromUrl !== active && SETS.some(([id]) => id === fromUrl))
      choose(fromUrl as Set);
  });
</script>

{#if !hidden}
  <div class="dev-data-switch" role="radiogroup" aria-label="Library data (dev only)">
    {#each SETS as [id, label] (id)}
      <button
        type="button"
        role="radio"
        aria-checked={active === id}
        class:active={active === id}
        onclick={() => choose(id)}
      >
        {label}
      </button>
    {/each}
  </div>
{/if}

<style>
  .dev-data-switch {
    position: fixed;
    left: 50%;
    bottom: 4px;
    z-index: 100;
    transform: translateX(-50%);
    display: flex;
    gap: 2px;
    padding: 2px;
    border-radius: 999px;
    background: #d4d4d8;
    font:
      11px/1 system-ui,
      sans-serif;
    opacity: 0.85;
  }
  button {
    padding: 4px 8px;
    border-radius: 999px;
    color: #3f3f46;
    white-space: nowrap;
  }
  button.active {
    background: #fff;
    color: #18181b;
  }
</style>

<script lang="ts">
  import { albumTint } from '#lib/album-tint.ts';
  import { computeInitials } from '#lib/formatters.ts';

  /**
   * Lightweight artwork renderer for `/share/[token]` (mirrors Cover + NowPlayingArt without
   * pulling `media-urls.ts` or `tailwind-merge`). When `playing` is provided, renders in hero
   * mode with Apple-Music-style 85%/100% scale & shadow transition; otherwise renders a thumbnail.
   */
  type Props = {
    artist: string;
    title: string;
    coverUrl?: string | null;
    size?: number;
    corner?: number;
    /** Hero mode: true while the shown song is playing. Omit for a thumbnail. */
    playing?: boolean;
    class?: string;
  };

  const {
    artist,
    title,
    coverUrl = null,
    size = 176,
    corner = 6,
    playing,
    class: className
  }: Props = $props();

  const hero = $derived(playing !== undefined);
  const tint = $derived(albumTint(artist || 'Unknown', title || 'Unknown'));
  const initials = $derived(computeInitials(title));

  let failed = $state(false);
  $effect(() => {
    void coverUrl;
    failed = false;
  });

  const activeUrl = $derived(!failed ? coverUrl : null);
</script>

{#snippet tile(extraClass?: string)}
  <div
    class={[
      'mh-cover relative isolate grid place-items-center overflow-hidden shadow-sm',
      extraClass
    ]}
    style="width: {size}px; height: {size}px; border-radius: {corner}px; background: {tint.from};"
  >
    {#if !activeUrl}
      <div
        aria-hidden="true"
        class="relative z-[2] font-bold tracking-[-0.04em] text-white/95"
        style="font-size: {size / 3.6}px;"
      >
        {initials}
      </div>
    {:else}
      <img
        src={activeUrl}
        alt=""
        width={size}
        height={size}
        loading="lazy"
        decoding="async"
        onerror={() => {
          failed = true;
        }}
        onanimationend={(e) => e.currentTarget.classList.remove('mh-cover-fade-in')}
        class="mh-cover-img mh-cover-fade-in absolute inset-0 z-[3] block size-full object-cover"
      />
    {/if}
  </div>
{/snippet}

{#if hero}
  <div
    class={[
      'aspect-square transition-transform duration-[400ms] ease-[cubic-bezier(0.32,0.72,0,1)] will-change-transform',
      playing ? 'scale-100' : 'scale-[0.85]',
      className
    ]}
  >
    {@render tile(
      playing
        ? 'h-full! w-full! transition-shadow duration-[400ms] shadow-[0_24px_60px_rgb(0_0_0/0.5)]!'
        : 'h-full! w-full! transition-shadow duration-[400ms] shadow-[0_10px_28px_rgb(0_0_0/0.35)]!'
    )}
  </div>
{:else}
  {@render tile(className)}
{/if}

<style>
  .mh-cover-fade-in {
    animation: mh-cover-fade 240ms ease-out;
  }

  @keyframes mh-cover-fade {
    from {
      opacity: 0;
    }
    to {
      opacity: 1;
    }
  }

  @media (prefers-reduced-motion: reduce) {
    .mh-cover-fade-in {
      animation: none;
    }
  }
</style>

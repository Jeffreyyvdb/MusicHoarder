<script lang="ts">
  import { releaseMedia } from '#lib/actions/release-media.ts';
  import { formatElapsed } from '#lib/formatters.ts';

  // The frame preview over the video's scrubber, as on YouTube: a small second copy of the clip,
  // seeked to the time under the pointer, with that time and the lyric line sung there beside it.
  // It loads only the clip's metadata until the first scrub, and asks for one frame at a time: a
  // seek still on its way is left to land and only the newest target is sent after it, so a fast
  // drag never queues a range request per pixel (#739).
  let {
    src,
    time,
    offsetS,
    line
  }: {
    src: string;
    /** The song time under the pointer, in seconds. */
    time: number;
    /** The song's video sync offset in seconds (video time = song time + offset). */
    offsetS: number;
    /** The lyric line sung at `time`, if the song has synced lyrics. */
    line: string | null;
  } = $props();

  let videoEl = $state<HTMLVideoElement | null>(null);
  let hasFrame = $state(false);
  let pending: number | null = null;

  function pump() {
    const el = videoEl;
    if (!el || pending === null || el.seeking || el.readyState < 1) return;
    const target = Math.min(pending, Number.isFinite(el.duration) ? el.duration : pending);
    pending = null;
    if (Math.abs(el.currentTime - target) > 0.2) {
      el.currentTime = target;
    } else if (!hasFrame) {
      if (el.readyState >= 2) hasFrame = true;
      else el.currentTime = target;
    }
  }

  $effect(() => {
    void src;
    hasFrame = false;
  });

  $effect(() => {
    pending = Math.max(0, time + offsetS);
    pump();
  });
</script>

<div class="flex flex-col items-center gap-1.5">
  <div
    class="aspect-video w-40 overflow-hidden rounded-md bg-black shadow-[0_4px_16px_rgb(0_0_0/0.5)] ring-1 ring-white/25 sm:w-48"
  >
    <video
      bind:this={videoEl}
      {src}
      muted
      playsinline
      preload="metadata"
      aria-hidden="true"
      tabindex="-1"
      class="size-full object-contain transition-opacity duration-100"
      class:opacity-0={!hasFrame}
      onloadedmetadata={pump}
      onloadeddata={() => {
        if (videoEl && !videoEl.seeking && pending === null) hasFrame = true;
        pump();
      }}
      onseeked={() => {
        hasFrame = true;
        pump();
      }}
      use:releaseMedia
    ></video>
  </div>
  <p
    class="flex max-w-[min(22rem,80vw)] items-baseline gap-1.5 rounded-md bg-black/75 px-2 py-0.5 text-white"
  >
    <span class="text-footnote shrink-0 font-semibold tabular-nums">{formatElapsed(time)}</span>
    {#if line}
      <span class="text-footnote truncate">{line}</span>
    {/if}
  </p>
</div>

<script lang="ts" module>
  /** Read-only shape VideoBackdrop needs; SongVideo satisfies it, and the share page builds one from ShareTrack. */
  export interface VideoBackdropSource {
    readonly playable: boolean;
    readonly songId: number | null;
    readonly offsetMs: number;
    readonly generation: number;
    readonly info: {
      readonly status?: string;
      readonly durationSeconds?: number | null;
      readonly letterbox?: number | null;
      readonly pillarbox?: number | null;
    } | null;
  }
</script>

<script lang="ts">
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';

  // Now Playing's background. Three layers, and no backdrop-filter anywhere (lyrics repaint every
  // frame over it): the cover, blown up and blurred into a wash; a black dim sized per cover so
  // white text always clears its contrast (see cover-dim.ts); and — when a music video is attached,
  // the pref is on and this song is the one playing — the muted video itself, cross-fading in once
  // its first frame decodes. The <video> follower and matte cropping live in VideoBackdropVideo so
  // tracks without a music video (and cold /share/[token] loads) never download video playback code.
  let {
    songId,
    ambientUrl,
    dimAlpha,
    video,
    streamUrl,
    isCurrent,
    playback,
    blurred = false,
    showing = $bindable(false)
  }: {
    songId: number;
    ambientUrl: string | null;
    /** The dim layer's alpha for this cover (cover-dim.ts). */
    dimAlpha: number;
    video: VideoBackdropSource;
    /** Override the stream URL (used by the anonymous share page). */
    streamUrl?: string;
    /** Override whether this song is the active player stream (share links match streamUrl too). */
    isCurrent?: boolean;
    /** Optional standalone playback bridge (used by `/share/[token]`). */
    playback?: SharePlaybackBridge;
    /** Video mode is up: soften the clip into a glow behind the watch view. */
    blurred?: boolean;
    /** Out: the video is up (the overlay adds a text halo for legibility over moving pictures). */
    showing?: boolean;
  } = $props();

  $effect(() => {
    if (!video.playable) showing = false;
  });
</script>

{#snippet videoScrim()}
  <!-- Shared gradient scrim (no backdrop blur — it would mush the video) pinned to the
       same contrast floor tokens as .np-dim in app.css. -->
  <div class="mh-video-scrim pointer-events-none absolute inset-0" aria-hidden="true"></div>
{/snippet}

<!-- A <video> paints nothing until its first frame is decoded, so the cover wash and the dim stay
     mounted under it; without them that window would show the overlay's own black. -->
{#if ambientUrl}
  <img
    src={ambientUrl}
    alt=""
    aria-hidden="true"
    data-mh-decor="backdrop"
    draggable="false"
    class="pointer-events-none absolute inset-0 size-full scale-150 object-cover blur-[64px] saturate-150"
  />
{/if}
<div
  class="np-dim pointer-events-none absolute inset-0"
  style="--np-dim: {dimAlpha}"
  aria-hidden="true"
  data-mh-decor="backdrop"
></div>
{#if video.playable}
  {#await import('./VideoBackdropVideo.svelte') then { default: VideoBackdropVideo }}
    <VideoBackdropVideo
      {songId}
      {video}
      {streamUrl}
      {isCurrent}
      {playback}
      {blurred}
      bind:showing
      scrim={videoScrim}
    />
  {:catch}
    <!-- Keep the static ambient wash and dim layer if the video backdrop chunk fails to load. -->
  {/await}
{/if}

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
  import { MediaQuery } from 'svelte/reactivity';
  import { getSongVideoStreamUrl } from '#lib/api-client.ts';
  import { cropMatte } from '#lib/actions/crop-matte.ts';
  import { releaseMedia } from '#lib/actions/release-media.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { videoBackdropPrefs } from '#lib/stores/video-backdrop-prefs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { BACKDROP_GIVE_UP_S, createVideoFollower } from '#lib/video-follow.ts';

  // Now Playing's background. Three layers, and no backdrop-filter anywhere (lyrics repaint every
  // frame over it): the cover, blown up and blurred into a wash; a black dim sized per cover so
  // white text always clears its contrast (see cover-dim.ts); and — when a music video is attached,
  // the pref is on and this song is the one playing — the muted video itself, cross-fading in once
  // its first frame decodes. The video fills the screen with its picture, not its frame: black bars
  // baked into the file are cropped (crop-matte.ts), or a letterbox's edge would cut a hard line
  // across the player wherever it happened to land — through Info's section control, say.
  //
  // The audio element in the player store is the master clock: the <video> is slaved to it
  // through the per-song sync offset (videoTime = audioTime + offsetMs/1000) by the rule in
  // #lib/video-follow. The store's 10 Hz currentTime writes double as the
  // drift ticker, so no extra timer is needed; a divergence from seek/resume/track-change trips
  // the same rule.
  //
  // What the video IS (status, offset, admin actions) lives in the shared SongVideo, which the
  // Video mode and the Manage video sheet read too — a nudge moves this backdrop live.
  //
  // While Video mode is up the same clip plays in the middle, and a sharp copy behind it reads as
  // the picture twice, so the backdrop goes out of focus (`blurred`) into a glow of the colours on
  // screen. It keeps playing rather than falling back to the cover: the glow follows the picture.
  let {
    songId,
    ambientUrl,
    dimAlpha,
    video,
    streamUrl,
    isCurrent,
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
    /** Video mode is up: soften the clip into a glow behind the watch view. */
    blurred?: boolean;
    /** Out: the video is up (the overlay adds a text halo for legibility over moving pictures). */
    showing?: boolean;
  } = $props();

  const follower = createVideoFollower({ giveUpAfterS: BACKDROP_GIVE_UP_S });

  let videoEl = $state<HTMLVideoElement | null>(null);
  let videoReady = $state(false); // first frame decoded — until then the <video> paints nothing
  let videoEnded = $state(false);
  let videoFailed = $state(false);
  let videoLoadRetries = 0; // non-reactive: only read inside the onerror handler

  const reduceMotion = new MediaQuery('(prefers-reduced-motion: reduce)');

  const isCurrentSong = $derived(isCurrent ?? playerStore.currentSong?.id === songId);
  const offsetMs = $derived(video.offsetMs);
  const showVideo = $derived(
    video.playable &&
      video.songId === songId &&
      videoBackdropPrefs.enabled &&
      isCurrentSong &&
      !videoEnded &&
      !videoFailed &&
      !reduceMotion.current
  );

  $effect(() => {
    showing = showVideo && videoReady;
  });

  // New song, or a refetch settled: the new file deserves a clean slate even when the old one had
  // failed or ended.
  $effect(() => {
    void songId;
    void video.generation;
    videoReady = false;
    videoEnded = false;
    videoFailed = false;
    videoLoadRetries = 0;
    follower.reset();
  });

  // Slave the video's transport state to the audio's. Effects here only read player/pref state and
  // write to the DOM element or local flags (guarded by inequality) — never read-modify-write
  // shared store state (see the registerPanel hazard in player.svelte.ts).
  $effect(() => {
    const el = videoEl;
    if (!el) return;
    if (playerStore.isPlaying && !videoEnded) {
      void el.play().catch(() => {});
    } else {
      el.pause();
    }
  });

  // At the audio's rate (a set speed, a held 2×), or the clip falls behind and the follower keeps
  // dragging it back. A new source resets `playbackRate` to the default.
  $effect(() => {
    const el = videoEl;
    if (!el) return;
    el.defaultPlaybackRate = playerStore.playbackRate;
    el.playbackRate = playerStore.playbackRate;
  });

  $effect(() => {
    const el = videoEl;
    if (!el || !showVideo) return;
    const mapped = playerStore.currentTime + offsetMs / 1000;

    if (mapped < 0) {
      // The song is positioned before the video's start (negative mapped time): hold the first
      // frame until the audio catches up.
      if (!el.paused) el.pause();
      if (el.currentTime !== 0) el.currentTime = 0;
      return;
    }

    const videoDuration = el.duration;
    if (Number.isFinite(videoDuration) && mapped >= videoDuration - 0.05) {
      // Song outlives the clip — fall back to artwork (the `ended` handler flips the same flag;
      // this catches seeks past the end that never fire `ended`).
      if (!videoEnded) videoEnded = true;
      return;
    }

    const step = follower.step({
      videoTime: el.currentTime,
      seeking: el.seeking,
      mapped,
      now: performance.now()
    });
    if (step.kind === 'seek') el.currentTime = step.to;
    else if (step.kind === 'give-up') videoFailed = true;
    if (playerStore.isPlaying && el.paused) {
      void el.play().catch(() => {});
    }
  });

  // Re-show the video when the user seeks back before its end.
  $effect(() => {
    const info = video.info;
    if (!videoEnded || info?.status !== 'Ready') return;
    const duration = info.durationSeconds;
    const mapped = playerStore.currentTime + offsetMs / 1000;
    if (duration != null && mapped < duration - 1) {
      videoEnded = false;
    }
  });

  // A dropped stream request (proxy blip, API restarting) used to flip the backdrop to artwork
  // for the rest of the song — give the <video> a couple of reloads before giving up.
  const VIDEO_LOAD_RETRY_DELAYS_MS = [1000, 3000];
  function onVideoError() {
    const attempt = videoLoadRetries;
    if (attempt >= VIDEO_LOAD_RETRY_DELAYS_MS.length) {
      videoFailed = true;
      return;
    }
    videoLoadRetries = attempt + 1;
    const id = songId;
    setTimeout(() => {
      if (songId === id) videoEl?.load();
    }, VIDEO_LOAD_RETRY_DELAYS_MS[attempt]);
  }
</script>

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
{#if showVideo}
  <!-- Decorative, always-muted backdrop; the player's audio element is the actual sound.
       Cross-fades in over the ambient art once the first frame is decoded. -->
  <div
    data-mh-crt=""
    data-ready={videoReady || undefined}
    class={cn(
      'mh-crossfade pointer-events-none absolute inset-0 overflow-hidden transition-opacity duration-500',
      videoReady ? 'opacity-100' : 'opacity-0'
    )}
  >
    <video
      bind:this={videoEl}
      src={streamUrl ?? getSongVideoStreamUrl(songId)}
      muted
      playsinline
      preload="auto"
      aria-hidden="true"
      tabindex="-1"
      class={cn(
        'absolute inset-0 size-full object-cover transition-[filter,scale] duration-500',
        // Scaled past the edges so the blur's soft rim falls outside the clip.
        blurred && 'scale-125 blur-[48px]'
      )}
      use:cropMatte={{ letterbox: video.info?.letterbox, pillarbox: video.info?.pillarbox }}
      use:releaseMedia
      onloadstart={() => (videoReady = false)}
      onloadeddata={() => {
        videoReady = true;
        videoLoadRetries = 0; // healthy again — a later mid-play blip gets fresh retries
      }}
      onended={() => (videoEnded = true)}
      onerror={onVideoError}
    ></video>
    <!-- Gradient scrim (no backdrop blur — it would mush the video) for text legibility: heavier
         at the top and bottom where the chrome/transport text lives, lighter mid-frame. -->
    <div class="absolute inset-0 bg-gradient-to-b from-black/75 via-black/45 to-black/85"></div>
  </div>
{/if}

<style>
  .np-dim {
    background: rgb(0 0 0 / var(--np-dim, 0.6));
  }
  /* Increase Contrast and Reduce Transparency both ask for less of the picture showing through:
     deepen the dim rather than blurring more. */
  @media (prefers-contrast: more), (prefers-reduced-transparency: reduce) {
    .np-dim {
      background: rgb(0 0 0 / max(var(--np-dim, 0.6), 0.8));
    }
  }
</style>

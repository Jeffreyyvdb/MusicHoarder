<script lang="ts">
  import type { Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { getSongVideoStreamUrl } from '#lib/media-urls.ts';
  import { cropMatte } from '#lib/actions/crop-matte.ts';
  import { releaseMedia } from '#lib/actions/release-media.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { videoBackdropPrefs } from '#lib/stores/video-backdrop-prefs.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import { BACKDROP_GIVE_UP_S, createVideoFollower } from '#lib/video-follow.ts';
  import type { VideoBackdropSource } from './VideoBackdrop.svelte';

  let {
    songId,
    video,
    streamUrl,
    isCurrent,
    playback,
    blurred = false,
    showing = $bindable(false),
    scrim
  }: {
    songId: number;
    video: VideoBackdropSource;
    streamUrl?: string;
    isCurrent?: boolean;
    playback?: SharePlaybackBridge;
    blurred?: boolean;
    showing?: boolean;
    scrim: Snippet;
  } = $props();

  const player = $derived(playback ?? playerStore);
  const follower = createVideoFollower({ giveUpAfterS: BACKDROP_GIVE_UP_S });

  let videoEl = $state<HTMLVideoElement | null>(null);
  let videoReady = $state(false); // first frame decoded — until then the <video> paints nothing
  let videoEnded = $state(false);
  let videoFailed = $state(false);
  let videoLoadRetries = 0; // non-reactive: only read inside the onerror handler

  const reduceMotion = new MediaQuery('(prefers-reduced-motion: reduce)');

  const isCurrentSong = $derived(isCurrent ?? player.currentSong?.id === songId);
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
  $effect(() => () => {
    showing = false;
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
    if (player.isPlaying && !videoEnded) {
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
    el.defaultPlaybackRate = player.playbackRate;
    el.playbackRate = player.playbackRate;
  });

  $effect(() => {
    const el = videoEl;
    if (!el || !showVideo) return;
    const mapped = player.currentTime + offsetMs / 1000;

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
    if (player.isPlaying && el.paused) {
      void el.play().catch(() => {});
    }
  });

  // Re-show the video when the user seeks back before its end.
  $effect(() => {
    const info = video.info;
    if (!videoEnded || info?.status !== 'Ready') return;
    const duration = info.durationSeconds;
    const mapped = player.currentTime + offsetMs / 1000;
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
    {@render scrim()}
  </div>
{/if}

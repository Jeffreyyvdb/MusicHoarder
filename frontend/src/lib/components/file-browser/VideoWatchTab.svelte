<script lang="ts" module>
  import type { Snippet } from 'svelte';
  import type { MediaAvailability } from './now-playing/media-availability.ts';

  /** What a housing around the picture is handed (see the `housing` prop). */
  export interface VideoHousing {
    /** The picture itself. Render it once, as the screen; it carries `data-kit="display-screen"`. */
    screen: Snippet;
    /** The song shown is the one playing, and it is playing. */
    playing: boolean;
    /** The picture is fullscreen (or the full-window overlay), out of the housing. */
    expanded: boolean;
    toggleFullscreen: () => void;
    lyricsVisible: boolean;
    /** `none` while the key must not act: no lyrics to show, or a fullscreen picture over the sheet that would offer them. */
    lyricsAvailability: MediaAvailability;
    toggleLyrics: () => void;
  }
</script>

<script lang="ts">
  import { Pause, Play } from '@lucide/svelte';
  import { videoClipEndedAnnouncement } from '#lib/announcements.ts';
  import { getSongVideoStreamUrl } from '#lib/media-urls.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { canTriggerCharacterShortcut } from '#lib/keyboard.ts';
  import { seekTargetForKey } from '#lib/player-seek.ts';
  import {
    blurAfterPointerClick,
    cn,
    mediaFocusRingClass,
    mediaFocusRingInsetClass
  } from '#lib/utils.ts';
  import { tick, untrack } from 'svelte';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { glide } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import { createVideoFollower } from '#lib/video-follow.ts';
  import { modalContain } from '#lib/actions/modal-contain.ts';
  import { releaseMedia } from '#lib/actions/release-media.ts';
  import {
    ARROW_BURST_CAP_S,
    ARROW_SKIP_S,
    HOLD_MS,
    HOLD_RATE,
    TAP_SKIP_S,
    classifyTap,
    createSkipBurst,
    tapZone,
    type SkipDirection,
    type TapZone
  } from '#lib/video-player/gestures.ts';
  import {
    pictureInPictureSupported,
    togglePictureInPicture,
    watchPictureInPicture
  } from '#lib/video-player/picture-in-picture.ts';
  import {
    canHideControls,
    dismissResumeChip,
    isChromePinned,
    type ResumeDismissReason
  } from '#lib/video-player/chrome.ts';
  import { buildCaptionsVtt } from '#lib/video-player/captions-vtt.ts';
  import { readResume, saveResume } from '#lib/video-player/resume.ts';
  import VideoOsd, { type SkipHint, type VolumeHint } from './VideoOsd.svelte';
  import VideoControlBar from './VideoControlBar.svelte';

  // Watch mode for the music video: the clip fitted into all of Now Playing's middle (a phone) or
  // right column (lg) — as large as its shape allows, like Android's `fitClip` — and expandable to
  // fullscreen. It handles like YouTube's player, on purpose, because that is the one people know:
  // a bar over the picture (scrubber with a frame preview, time, lyrics, picture-in-picture,
  // fullscreen) that hides while the video plays; a click plays or pauses, a double-click goes
  // fullscreen; holding the picture or Space plays at 2×; on a touch screen a tap shows the controls
  // and a double tap on a side skips 10s; the keys are YouTube's (see `onWindowKeyDown`); a video
  // picks up where it was left. Fullscreen adds a title card and Previous/Next, since the app is
  // hidden there. Same slave-sync model as the backdrop — the store's audio
  // element is the master clock and the (muted) video follows it through the per-song offset,
  // by the rule in #lib/video-follow. That is also what makes the scrubber
  // work: it seeks the *audio*, and the next sync pass drags the video to the new position.
  // When the song shown isn't the one playing, the frame holds the first frame with a play hint.
  let {
    songId,
    offsetMs,
    title,
    artist,
    streamUrl,
    isCurrent,
    playback,
    fallbackDuration = 0,
    generation = 0,
    caption,
    housing,
    lyricsVisible = false,
    lyricsAvailability = 'ready',
    onToggleLyrics,
    lyricsOverlay,
    syncedLyrics,
    secondarySynced,
    captionsUrl,
    captionsLang,
    onPlayRequest
  }: {
    songId: number;
    offsetMs: number;
    title: string;
    artist: string;
    /** Override the stream URL (used by the anonymous share page). */
    streamUrl?: string;
    /** Override whether this song is the active player stream (share links match streamUrl too). */
    isCurrent?: boolean;
    /** Optional standalone playback bridge (used by `/share/[token]`). */
    playback?: SharePlaybackBridge;
    /** Track length in seconds, used for the timeline before the song is loaded. */
    fallbackDuration?: number;
    /** Bumped when a refetched file lands, so a failed or ended clip gets a clean slate. */
    generation?: number;
    /** A line under the picture (the sync status); the clip is fitted to leave it room. */
    caption?: Snippet;
    /**
     * Sets the picture in a housing — the hardware skin's MH-2 (#lib/hardware), a bezel with a
     * plate and a fullscreen key. The housing renders the picture as its screen and brings its own
     * way into fullscreen and shows the status line, so the frame drops its inline button and its
     * caption; whatever room the housing takes around the picture is measured and left out of the
     * fit.
     */
    housing?: Snippet<[VideoHousing]>;
    lyricsVisible?: boolean;
    /** What the Lyrics toggle does for this song; `offer` asks first (see `media-availability.ts`). */
    lyricsAvailability?: MediaAvailability;
    onToggleLyrics?: () => void;
    lyricsOverlay?: Snippet;
    /** The song's synced lyrics (LRC): the scrub preview names the line sung at its time and feeds the native captions track. */
    syncedLyrics?: string;
    /** Optional secondary synced LRC (translation/pronunciation) merged into the native captions track. */
    secondarySynced?: string;
    /** Optional external WebVTT file URL; when provided, takes precedence over the generated LRC track. */
    captionsUrl?: string;
    /** Optional BCP 47 language tag for the `<track kind="captions">` element. */
    captionsLang?: string;
    onPlayRequest: () => void;
  } = $props();

  const player = $derived(playback ?? playerStore);
  const follower = createVideoFollower();
  const uid = $props.id();
  const fullscreenTitleId = `${uid}-title`;
  /** How long the fullscreen controls linger after the last pointer move. */
  const CONTROLS_IDLE_MS = 3000;

  let frameEl = $state<HTMLElement | null>(null);
  let pictureEl = $state<HTMLButtonElement | null>(null);
  let videoEl = $state<HTMLVideoElement | null>(null);
  let trackEl = $state<HTMLTrackElement | null>(null);
  let videoFailed = $state(false);
  let clipOver = $state(false);
  let videoLoadRetries = 0; // non-reactive: only read inside the onerror handler

  // The frame takes the clip's own shape, fitted into the stage less the caption: the biggest box
  // of that ratio that fits, never a cap in pixels, so a big screen gets a big picture. The ratio
  // is the decoded frame's (16:9 until the metadata says otherwise).
  let stageWidth = $state(0);
  let stageHeight = $state(0);
  let captionHeight = $state(0);
  const shownCaption = $derived(housing ? undefined : caption);
  let ratio = $state(16 / 9);
  // The housing's own size around the picture (its plate, bezel and keys), measured: the picture is
  // fitted into the stage less that, so the whole device fits.
  let housingEl = $state<HTMLElement | null>(null);
  let chromeWidth = $state(0);
  let chromeHeight = $state(0);
  const fit = $derived.by(() => {
    const width = Math.max(0, stageWidth - chromeWidth);
    const height = Math.max(0, stageHeight - (shownCaption ? captionHeight : 0) - chromeHeight);
    if (width * height === 0) return { width: 0, height: 0 };
    return ratio >= width / height
      ? { width, height: Math.floor(width / ratio) }
      : { width: Math.floor(height * ratio), height };
  });
  function readRatio(e: Event) {
    const el = e.currentTarget as HTMLVideoElement;
    if (el.videoWidth > 0 && el.videoHeight > 0) ratio = el.videoWidth / el.videoHeight;
  }

  // A dropped stream request (proxy blip, API restarting) used to write off the tab with "could
  // not be played" — give the <video> a couple of reloads before giving up.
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

  async function retryVideo() {
    videoLoadRetries = 0;
    videoFailed = false;
    await tick();
    videoEl?.load();
  }

  // `expanded` drives the CSS overlay, which is both the presentation for the native
  // fullscreen element and the standalone fallback where element fullscreen is missing
  // (iPhone Safari only offers the video element's own player, which would strand the
  // audio master clock). `nativeFullscreen` tracks whether the browser actually took it,
  // so a user-driven exit (Esc, the browser's own control) can collapse the overlay too.
  let expanded = $state(false);
  // The offer sheet opens at z-70, under the fullscreen layer (z-80), so there it would be hidden.
  const lyricsKey = $derived<MediaAvailability>(
    lyricsVisible
      ? 'ready'
      : expanded && lyricsAvailability === 'offer'
        ? 'none'
        : lyricsAvailability
  );
  let nativeFullscreen = $state(false);
  let controlsVisible = $state(true);
  let pipSupported = $state(false);
  let pipActive = $state(false);
  let idleTimer: ReturnType<typeof setTimeout> | null = null;

  $effect(() => {
    const outer = housingEl;
    const inner = frameEl;
    // Fullscreen takes the picture out of the housing; keep the last measure for when it returns.
    if (!outer || !inner || expanded) return;
    const measure = () => {
      chromeWidth = Math.max(0, outer.offsetWidth - inner.offsetWidth);
      chromeHeight = Math.max(0, outer.offsetHeight - inner.offsetHeight);
    };
    // The observer's first callback measures, after layout and before the first paint.
    const observer = new ResizeObserver(measure);
    observer.observe(outer);
    observer.observe(inner);
    return () => observer.disconnect();
  });

  // The monitor opens on a 16:9 guess and grows (or shrinks) to the clip's shape once its metadata
  // says, and the picture travels to full screen and back, as one stretch on the compositor:
  // animating the size itself would lay the page out every frame while the music plays.
  let resizeFrom: DOMRect | undefined;
  let shownRatio: number | undefined;
  let shownExpanded: boolean | undefined;
  const resizing = (toggled: boolean) => (toggled ? frameEl : (housingEl ?? frameEl));
  $effect.pre(() => {
    const nextRatio = ratio;
    const nextExpanded = expanded;
    untrack(() => {
      const toggled = shownExpanded !== undefined && nextExpanded !== shownExpanded;
      const refit = shownRatio !== undefined && nextRatio !== shownRatio && !nextExpanded;
      resizeFrom = toggled || refit ? resizing(toggled)?.getBoundingClientRect() : undefined;
    });
  });
  $effect(() => {
    const nextRatio = ratio;
    const nextExpanded = expanded;
    untrack(() => {
      const el = resizing(shownExpanded !== undefined && nextExpanded !== shownExpanded);
      if (resizeFrom && el) glide(el, el, resizeFrom, true);
      resizeFrom = undefined;
      shownRatio = nextRatio;
      shownExpanded = nextExpanded;
    });
  });

  const isCurrentSong = $derived(isCurrent ?? player.currentSong?.id === songId);
  const isPlaying = $derived(isCurrentSong && player.isPlaying);

  let wasClipOverNotice = false;
  $effect(() => {
    const showingClipOver = clipOver && isCurrentSong;
    if (showingClipOver && !wasClipOverNotice) {
      liveAnnouncer.announce(videoClipEndedAnnouncement(), {
        politeness: 'polite',
        channel: 'video-clip-ended'
      });
    }
    wasClipOverNotice = showingClipOver;
  });
  const effectiveDuration = $derived(
    isCurrentSong && player.duration > 0 ? player.duration : fallbackDuration
  );

  // ── Native WebVTT captions ─────────────────────────────────────────────────────────────────
  // Generate a WebVTT Blob URL from synced LRC when no external captionsUrl is supplied so
  // captions survive Picture-in-Picture and honour OS/browser caption styling (WCAG SC 1.2.2).
  const generatedVtt = $derived(
    captionsUrl || !syncedLyrics
      ? null
      : buildCaptionsVtt(syncedLyrics, {
          offsetMs,
          durationS: effectiveDuration,
          secondarySynced
        })
  );
  let generatedTrackUrl = $state<string | null>(null);
  $effect(() => {
    const vtt = generatedVtt;
    if (!vtt) {
      generatedTrackUrl = null;
      return;
    }
    const url = URL.createObjectURL(new Blob([vtt], { type: 'text/vtt;charset=utf-8' }));
    generatedTrackUrl = url;
    return () => {
      URL.revokeObjectURL(url);
    };
  });
  const activeTrackUrl = $derived(captionsUrl || generatedTrackUrl);

  // The lyrics overlay follows the audio clock (it outlives a clip shorter than its song) and
  // moves clear of the control bar; native cues do neither. So the track only takes over where
  // the overlay can't be seen: in Picture-in-Picture, or when the caller passes no overlay.
  const nativeCaptions = $derived(Boolean(activeTrackUrl) && (pipActive || !lyricsOverlay));

  // `'hidden'` rather than `'disabled'` otherwise, so the track stays toggleable (WCAG G87).
  $effect(() => {
    const track = trackEl?.track;
    if (!track) return;
    const desiredMode: TextTrackMode = lyricsVisible && nativeCaptions ? 'showing' : 'hidden';
    if (track.mode !== desiredMode) {
      track.mode = desiredMode;
    }
  });

  // Mirror native Picture-in-Picture / browser caption toggles back to the app toggle.
  $effect(() => {
    const el = videoEl;
    if (!el || !nativeCaptions || !el.textTracks) return;
    const onTextTrackChange = () => {
      const track = trackEl?.track;
      if (!track) return;
      const isShowing = track.mode === 'showing';
      if (isShowing !== lyricsVisible) {
        onToggleLyrics?.();
      }
    };
    el.textTracks.addEventListener('change', onTextTrackChange);
    return () => {
      el.textTracks.removeEventListener('change', onTextTrackChange);
    };
  });

  // New song (or a refetched file), fresh slate for the failure/retry state.
  $effect(() => {
    void songId;
    void generation;
    videoLoadRetries = 0;
    videoFailed = false;
    clipOver = false;
    follower.reset();
  });

  $effect(() => {
    const el = videoEl;
    if (!el) return;
    if (isCurrentSong && player.isPlaying && !clipOver) {
      void el.play().catch(() => {});
    } else {
      el.pause();
    }
  });

  $effect(() => {
    const el = videoEl;
    if (!el || !isCurrentSong) return;
    const mapped = player.currentTime + offsetMs / 1000;

    if (mapped < 0) {
      // Song position precedes the clip's start — hold the first frame until it catches up.
      if (!el.paused) el.pause();
      if (el.currentTime !== 0) el.currentTime = 0;
      if (clipOver) clipOver = false;
      return;
    }

    const duration = el.duration;
    if (Number.isFinite(duration) && mapped >= duration - 0.05) {
      // The song outlives the clip: hold the final frame instead of looping.
      if (!clipOver) clipOver = true;
      return;
    }
    if (clipOver) clipOver = false;

    const step = follower.step({
      videoTime: el.currentTime,
      seeking: el.seeking,
      mapped,
      now: performance.now()
    });
    if (step.kind === 'seek') el.currentTime = step.to;
    if (player.isPlaying && el.paused) {
      void el.play().catch(() => {});
    }
  });

  // The clip plays at the audio's rate, or it falls behind at 2× (or a set speed) and the follower
  // drags it back with a seek every few ticks. A new source resets `playbackRate` to the default.
  $effect(() => {
    const el = videoEl;
    if (!el) return;
    const rate = player.playbackRate;
    el.defaultPlaybackRate = rate;
    el.playbackRate = rate;
  });

  // Lock body scroll while the overlay covers the app; restore on collapse/unmount. (On iOS,
  // overscroll-behavior does not stop a drag on a non-scrolling overlay from moving the page.)
  $effect(() => {
    if (!expanded) return;
    const prev = document.body.style.overflow;
    document.body.style.overflow = 'hidden';
    return () => {
      document.body.style.overflow = prev;
    };
  });

  // Auto-hide the chrome while the video plays so it never sits on the picture; a mouse moving
  // over the frame brings it back, and on touch a tap does.
  $effect(() => {
    if (!isPlaying) {
      controlsVisible = true;
      return;
    }
    scheduleHide();
    return () => {
      if (idleTimer) clearTimeout(idleTimer);
      idleTimer = null;
    };
  });

  $effect(() => () => {
    if (idleTimer) clearTimeout(idleTimer);
  });

  let barFocused = $state(false);
  let osdFocused = $state(false);
  let osdHovered = $state(false);
  const chromePinned = $derived(isChromePinned({ barFocused, osdFocused, osdHovered }));

  function scheduleHide() {
    if (idleTimer) clearTimeout(idleTimer);
    idleTimer = setTimeout(() => {
      // Not while scrubbing, hovering the resume chip, or while keyboard focus is in the chrome.
      if (
        canHideControls(isPlaying, {
          scrubbing: scrub !== null,
          barFocused,
          osdFocused,
          osdHovered
        })
      )
        controlsVisible = false;
      else if (isPlaying) scheduleHide();
    }, CONTROLS_IDLE_MS);
  }

  function wakeControls() {
    controlsVisible = true;
    if (isPlaying) scheduleHide();
  }

  function hideControls() {
    if (
      !canHideControls(isPlaying, { scrubbing: scrub !== null, barFocused, osdFocused, osdHovered })
    )
      return;
    if (idleTimer) clearTimeout(idleTimer);
    idleTimer = null;
    controlsVisible = false;
  }

  function onBarFocusChange(focused: boolean) {
    barFocused = focused;
    if (focused) wakeControls();
    else if (isPlaying) scheduleHide();
  }

  function onOsdFocusChange(focused: boolean) {
    osdFocused = focused;
    if (focused) wakeControls();
    else if (isPlaying) scheduleHide();
  }

  function onOsdHoverChange(hovered: boolean) {
    osdHovered = hovered;
    if (hovered) wakeControls();
    else if (isPlaying) scheduleHide();
  }

  // ── Loading ────────────────────────────────────────────────────────────────────────────────
  // A spinner, but only once loading has taken 300ms: the follower's routine re-seeks land well
  // inside that, and a spinner flashing on each would be noise.
  const SPINNER_DELAY_MS = 300;
  let buffering = $state(true);
  let spinnerShown = $state(false);
  const wantsSpinner = $derived(
    isCurrentSong && !videoFailed && !clipOver && !pipActive && buffering
  );
  $effect(() => {
    if (!wantsSpinner) {
      spinnerShown = false;
      return;
    }
    const timer = setTimeout(() => (spinnerShown = true), SPINNER_DELAY_MS);
    return () => clearTimeout(timer);
  });

  // ── Resume ─────────────────────────────────────────────────────────────────────────────────
  // Where this video was left, per browser. Checked once per video when its song is the one playing
  // and has only just started (a song already under way is not moved), and saved every 5s of play
  // after that check, so the check reads the position before a fresh start overwrites it. Only on
  // this device's own player: a Connect session playing elsewhere is that device's business.
  // Share videos key by song id under a share namespace rather than the token-bearing stream URL.
  const resumeKey = $derived(streamUrl ? `share:${songId}` : `song:${songId}`);
  const RESUME_IF_BEFORE_S = 3;
  const RESUME_SAVE_EVERY_S = 5;
  let resumeChecked: string | null = null;
  let lastSavedBucket = -1;
  let resumedAt = $state<number | null>(null);

  function clearResumeChip(reason: ResumeDismissReason): boolean {
    const result = dismissResumeChip({ resumedAt, osdFocused, osdHovered }, reason);
    resumedAt = result.next.resumedAt;
    osdFocused = result.next.osdFocused;
    osdHovered = result.next.osdHovered;
    if (result.restoreFocus) {
      void tick().then(() => {
        pictureEl?.focus({ preventScroll: true });
      });
    }
    return result.seekToStart;
  }

  $effect(() => {
    const key = resumeKey;
    if (!isCurrentSong || !player.speedAdjustable || effectiveDuration <= 0) return;
    if (resumeChecked === key) return;
    untrack(() => {
      resumeChecked = key;
      lastSavedBucket = -1;
      clearResumeChip('song-change');
      if (player.currentTime > RESUME_IF_BEFORE_S) return;
      const at = readResume(key, effectiveDuration);
      if (at === null) return;
      player.seek(at);
      resumedAt = at;
    });
  });

  $effect(() => {
    void resumeKey;
    if (!isCurrentSong || !player.speedAdjustable) {
      untrack(() => {
        clearResumeChip('song-change');
      });
    }
  });

  // Browsers do not fire focusout/pointerleave when an element unmounts, so reset chip flags
  // whenever resumedAt clears.
  $effect(() => {
    if (resumedAt === null) {
      osdFocused = false;
      osdHovered = false;
    }
  });

  $effect(() => {
    const time = player.currentTime;
    if (!isCurrentSong || !player.speedAdjustable || resumeChecked !== resumeKey) return;
    const bucket = Math.floor(time / RESUME_SAVE_EVERY_S);
    if (bucket === lastSavedBucket) return;
    lastSavedBucket = bucket;
    saveResume(resumeKey, time, effectiveDuration);
  });

  $effect(
    () => () =>
      untrack(() => {
        if (isCurrentSong && player.speedAdjustable && resumeChecked === resumeKey) {
          saveResume(resumeKey, player.currentTime, effectiveDuration);
        }
      })
  );

  function startOver() {
    const shouldSeek = clearResumeChip('start-over');
    if (shouldSeek && isCurrentSong && player.speedAdjustable) player.seek(0);
  }

  function dismissResume() {
    clearResumeChip('dismiss');
  }

  // ── Skips and volume, with what they show on the picture ──────────────────────────────────
  const arrowBurst = createSkipBurst({ step: ARROW_SKIP_S, cap: ARROW_BURST_CAP_S });
  const tapBurst = createSkipBurst({ step: TAP_SKIP_S });
  const HINT_MS = 700;
  let hintKey = 0;
  let skipHint = $state<SkipHint | null>(null);
  let volumeHint = $state<VolumeHint | null>(null);
  let skipHintTimer: ReturnType<typeof setTimeout> | null = null;
  let volumeHintTimer: ReturnType<typeof setTimeout> | null = null;
  $effect(() => () => {
    if (skipHintTimer) clearTimeout(skipHintTimer);
    if (volumeHintTimer) clearTimeout(volumeHintTimer);
  });

  const canSeek = $derived(isCurrentSong && effectiveDuration > 0);

  function skip(burst: typeof arrowBurst, direction: SkipDirection) {
    if (!canSeek) return;
    const { by, total } = burst.press(direction, performance.now());
    if (by !== 0) {
      clearResumeChip('seek');
      player.seek(Math.max(0, Math.min(effectiveDuration, player.currentTime + by)));
    }
    skipHint = { total, key: ++hintKey };
    if (skipHintTimer) clearTimeout(skipHintTimer);
    skipHintTimer = setTimeout(() => (skipHint = null), HINT_MS);
  }

  function showVolume() {
    volumeHint = { level: player.volume, key: ++hintKey };
    if (volumeHintTimer) clearTimeout(volumeHintTimer);
    volumeHintTimer = setTimeout(() => (volumeHint = null), HINT_MS);
  }

  function nudgeVolume(by: number) {
    // Snapped to 5% steps, so a level set by dragging the slider lands back on the grid.
    player.setVolume(Math.round((player.volume + by) * 20) / 20);
    showVolume();
  }

  // ── Hold for 2× ────────────────────────────────────────────────────────────────────────────
  // Holding the picture (mouse or finger) or Space plays at 2× until it is let go, then goes back
  // to whatever speed was set. Only on this device's own player, while it plays.
  let holding = $state(false);
  let rateBeforeHold = 1;
  let holdTimer: ReturnType<typeof setTimeout> | null = null;

  function armHold(onActivate?: () => void) {
    cancelHoldTimer();
    holdTimer = setTimeout(() => {
      holdTimer = null;
      if (!isPlaying || !player.speedAdjustable || holding) return;
      rateBeforeHold = player.playbackRate;
      holding = true;
      onActivate?.();
      player.setPlaybackRate(HOLD_RATE);
    }, HOLD_MS);
  }

  function cancelHoldTimer() {
    if (holdTimer) clearTimeout(holdTimer);
    holdTimer = null;
  }

  /** Let go. Returns whether a hold was on, so the release is not also a click or a toggle. */
  function releaseHold(): boolean {
    cancelHoldTimer();
    if (!holding) return false;
    holding = false;
    player.setPlaybackRate(rateBeforeHold);
    return true;
  }

  $effect(() => {
    if (holding && (!isPlaying || !player.speedAdjustable)) releaseHold();
  });
  $effect(() => () => untrack(releaseHold));

  // ── Picture-in-picture ─────────────────────────────────────────────────────────────────────
  // The picture floats in the browser's own window while the audio keeps the clock. That window's
  // play and pause act on the (muted) video element, so they are passed on to the player.
  $effect(() => {
    const el = videoEl;
    if (!el) return;
    void streamUrl;
    void songId;
    void generation;
    const refresh = () => {
      pipSupported = pictureInPictureSupported(el);
    };
    refresh();
    el.addEventListener('loadedmetadata', refresh);
    const stopWatch = watchPictureInPicture(el, (active) => (pipActive = active));
    return () => {
      el.removeEventListener('loadedmetadata', refresh);
      stopWatch();
    };
  });

  function togglePip() {
    if (videoEl && pipSupported) return togglePictureInPicture(videoEl, pipActive);
    return Promise.resolve();
  }

  // The sync effects only play the element while the song plays and pause it while it does not,
  // so a play or pause that disagrees with the player came from the floating window's own button.
  function onVideoPlay() {
    if (pipActive && isCurrentSong && !player.isPlaying) void player.resume();
  }
  function onVideoPause() {
    if (!pipActive || !isCurrentSong || !player.isPlaying || clipOver) return;
    // The clip ended on its own: the song keeps playing, so do not pause it.
    if (videoEl?.ended) return;
    if (player.currentTime + offsetMs / 1000 < 0) return;
    player.pause();
  }

  // ── Fullscreen ─────────────────────────────────────────────────────────────────────────────
  let fullscreenOpener: HTMLElement | null = null;

  function restoreFullscreenFocus() {
    const target = fullscreenOpener;
    fullscreenOpener = null;
    if (target && target.isConnected && !target.closest('[inert], [aria-hidden="true"]')) {
      target.focus({ preventScroll: true });
      if (document.activeElement === target) return;
    }
    const fallback =
      frameEl?.querySelector<HTMLElement>('[data-video-fullscreen]:not([disabled])') ?? pictureEl;
    fallback?.focus({ preventScroll: true });
  }

  async function enterFullscreen() {
    const active = document.activeElement;
    fullscreenOpener = active instanceof HTMLElement && active !== document.body ? active : null;
    expanded = true;
    controlsVisible = true;
    const el = frameEl as (HTMLElement & { webkitRequestFullscreen?: () => Promise<void> }) | null;
    if (!el) return;
    try {
      if (el.requestFullscreen) {
        await el.requestFullscreen();
        nativeFullscreen = true;
      } else if (el.webkitRequestFullscreen) {
        await el.webkitRequestFullscreen();
        nativeFullscreen = true;
      }
    } catch {
      // Fullscreen was refused (permissions policy, no user gesture) — the CSS
      // overlay alone still gives a full-window view.
      nativeFullscreen = false;
    }
  }

  // The browser's full screen is left first: until it is, the frame still fills the screen, and the
  // picture would have nowhere to travel back from.
  async function collapse() {
    if (!expanded) return;
    nativeFullscreen = false;
    if (document.fullscreenElement) await document.exitFullscreen().catch(() => {});
    expanded = false;
    controlsVisible = true;
    await tick();
    restoreFullscreenFocus();
  }

  function toggleFullscreen() {
    if (expanded) void collapse();
    else void enterFullscreen();
  }

  function onFullscreenChange() {
    // The browser's own exit (Esc, the F11/toolbar control) has to collapse the overlay too.
    if (nativeFullscreen && !document.fullscreenElement) {
      nativeFullscreen = false;
      expanded = false;
      controlsVisible = true;
      void tick().then(restoreFullscreenFocus);
    }
  }

  function togglePlayback() {
    if (isCurrentSong) player.togglePlay();
    else onPlayRequest();
  }

  // ── Pointer on the picture ─────────────────────────────────────────────────────────────────
  // A mouse click plays or pauses and a double-click goes fullscreen, so its first click must not
  // also pause the song and its second resume it: the single-click toggle waits out the
  // double-click window and a dblclick cancels it. A touch tap is `classifyTap`'s: it shows the
  // controls rather than pausing, and double taps skip or go fullscreen.
  const DOUBLE_CLICK_MS = 250;
  /** A finger that moves this far is dragging (Now Playing's pull-down), not holding. */
  const HOLD_SLOP_PX = 10;
  let lastPointerType = '';
  let pointerStart: { x: number; y: number } | null = null;
  let swallowClick = false;
  let lastTap: { at: number; zone: TapZone } | null = null;
  let clickTimer: ReturnType<typeof setTimeout> | null = null;
  function cancelPendingClick() {
    if (clickTimer) clearTimeout(clickTimer);
    clickTimer = null;
  }
  $effect(() => cancelPendingClick);

  function onPicturePointerDown(e: PointerEvent) {
    lastPointerType = e.pointerType;
    swallowClick = false;
    if (e.button !== 0) return;
    pointerStart = { x: e.clientX, y: e.clientY };
    armHold(() => (swallowClick = true));
  }

  function onPicturePointerMove(e: PointerEvent) {
    if (e.pointerType === 'mouse') wakeControls();
    if (!pointerStart || holding) return;
    if (Math.hypot(e.clientX - pointerStart.x, e.clientY - pointerStart.y) > HOLD_SLOP_PX) {
      cancelHoldTimer();
      pointerStart = null;
    }
  }

  function onPicturePointerEnd() {
    pointerStart = null;
    if (releaseHold()) swallowClick = true;
  }

  function onPictureClick(event: MouseEvent) {
    blurAfterPointerClick(event);
    if (event.detail === 0) {
      cancelPendingClick();
      togglePlayback(); // the keyboard (Enter on the focused picture)
      return;
    }
    if (swallowClick) {
      swallowClick = false;
      return;
    }
    if (lastPointerType === 'touch' || lastPointerType === 'pen') {
      onTap(event);
      return;
    }
    if (event.detail > 1) return; // a double-click's second click: ondblclick has it
    cancelPendingClick();
    clickTimer = setTimeout(() => {
      clickTimer = null;
      togglePlayback();
    }, DOUBLE_CLICK_MS);
  }

  function onTap(event: MouseEvent) {
    if (!isCurrentSong) {
      onPlayRequest();
      return;
    }
    const rect = (event.currentTarget as HTMLElement).getBoundingClientRect();
    const zone = tapZone(event.clientX - rect.left, rect.width);
    const now = performance.now();
    const action = classifyTap({
      zone,
      now,
      lastTap,
      burstDirection: tapBurst.activeDirection(now)
    });
    lastTap = { at: now, zone };
    switch (action.kind) {
      case 'toggle-controls':
        tapBurst.reset();
        if (controlsVisible && isPlaying) hideControls();
        else wakeControls();
        break;
      case 'skip':
        skip(tapBurst, action.direction);
        break;
      case 'fullscreen':
        tapBurst.reset();
        lastTap = null;
        toggleFullscreen();
        break;
    }
  }

  function onPictureDblClick() {
    if (lastPointerType !== 'mouse') return; // touch double taps are `onTap`'s
    cancelPendingClick();
    toggleFullscreen();
  }

  // ── Keyboard ───────────────────────────────────────────────────────────────────────────────
  // YouTube's keys, while the picture is on screen: Space or K play and pause (Space held plays at
  // 2×), ←/→ skip 5s (quick presses add up to 15s), ↑/↓ change the volume, M mutes, F is
  // fullscreen, I is picture-in-picture, Esc leaves fullscreen. A key aimed at something that uses
  // it (a field, a slider, a menu, a dialog over the player) is left alone.
  let spaceDown = false;
  let spaceHeld = false;

  function keyIsOurs(e: KeyboardEvent): boolean {
    if (e.defaultPrevented || e.metaKey || e.ctrlKey || e.altKey) return false;
    const frame = frameEl;
    if (!frame || frame.getClientRects().length === 0) return false;
    const target = e.target instanceof Element ? e.target : null;
    if (!target || target === document.body) return true;
    if (
      target.tagName === 'INPUT' ||
      target.tagName === 'TEXTAREA' ||
      target.tagName === 'SELECT' ||
      (target instanceof HTMLElement && target.isContentEditable) ||
      target.closest(
        '[role="slider"], [role="menu"], [role="menuitem"], [role="menuitemcheckbox"], [role="menuitemradio"], [role="listbox"], [role="option"], [role="textbox"], [role="combobox"], [role="spinbutton"], [data-video-lyrics-scroll]'
      )
    )
      return false;
    const dialog = target.closest('[role="dialog"], [role="alertdialog"]');
    return !dialog || dialog.contains(frame);
  }

  function onWindowKeyDown(e: KeyboardEvent) {
    if (e.key === 'Escape' && !e.defaultPrevented && controlBar?.dismissScrubPreview()) {
      // Dismiss an active scrub preview first without moving pointer hover or keyboard focus,
      // leaving expanded fullscreen mode or any parent dialog open until a second Escape press.
      e.preventDefault();
      e.stopPropagation();
      return;
    }
    if (expanded && e.key === 'Escape') {
      // Let Escape dismiss the focused resume chip first; the next press exits fullscreen.
      if (resumedAt !== null && osdFocused) return;
      // Capture phase + stopPropagation: the track panel lives inside a bits-ui Dialog
      // that also closes on Escape, and collapsing the video must not close the panel.
      e.stopPropagation();
      void collapse();
      return;
    }
    if (!keyIsOurs(e)) return;
    const target = e.target instanceof Element ? e.target : null;
    const onButton = target !== pictureEl && target?.closest('button, a') != null;

    switch (e.key) {
      case ' ':
        if (onButton) return;
        e.preventDefault();
        if (e.repeat || spaceDown) return;
        spaceDown = true;
        spaceHeld = false;
        armHold(() => (spaceHeld = true));
        return;
      case 'k':
      case 'K':
        if (!canTriggerCharacterShortcut(e, { owner: frameEl })) return;
        e.preventDefault();
        wakeControls();
        togglePlayback();
        return;
      case 'f':
      case 'F':
        if (!canTriggerCharacterShortcut(e, { owner: frameEl })) return;
        e.preventDefault();
        toggleFullscreen();
        return;
      case 'i':
      case 'I':
        if (!pipSupported || !canTriggerCharacterShortcut(e, { owner: frameEl })) return;
        e.preventDefault();
        void togglePip();
        return;
      case 'm':
      case 'M':
        if (!player.speedAdjustable || !canTriggerCharacterShortcut(e, { owner: frameEl })) return;
        e.preventDefault();
        player.toggleMute();
        showVolume();
        return;
      case 'ArrowUp':
      case 'ArrowDown':
        if (!player.speedAdjustable) return;
        e.preventDefault();
        nudgeVolume(e.key === 'ArrowUp' ? 0.05 : -0.05);
        return;
      case 'ArrowLeft':
      case 'ArrowRight':
        if (!canSeek) return;
        e.preventDefault();
        wakeControls();
        skip(arrowBurst, e.key === 'ArrowLeft' ? -1 : 1);
        return;
    }
    if (!canSeek) return;
    const next = seekTargetForKey(e.key, player.currentTime, effectiveDuration);
    if (next === null) return;
    e.preventDefault();
    clearResumeChip('seek');
    wakeControls();
    player.seek(next);
  }

  function onWindowKeyUp(e: KeyboardEvent) {
    if (e.key !== ' ' || !spaceDown) return;
    const wasHeld = releaseHold() || spaceHeld;
    spaceDown = false;
    spaceHeld = false;
    e.preventDefault();
    if (wasHeld) return;
    wakeControls();
    togglePlayback();
  }

  // A hold must not outlive the window losing focus (its key-up would go elsewhere).
  function onWindowBlur() {
    spaceDown = false;
    spaceHeld = false;
    pointerStart = null;
    releaseHold();
  }

  // ── Scrubbing ──────────────────────────────────────────────────────────────────────────────
  let controlBar = $state<ReturnType<typeof VideoControlBar> | null>(null);
  let scrub = $state<{ time: number; ratio: number } | null>(null);
  function onScrub(at: { time: number; ratio: number } | null) {
    scrub = at;
    if (at) {
      clearResumeChip('seek');
      wakeControls();
    } else if (isPlaying) {
      scheduleHide();
    }
  }
</script>

<svelte:document onfullscreenchange={onFullscreenChange} />
<svelte:window
  onkeydowncapture={onWindowKeyDown}
  onkeyupcapture={onWindowKeyUp}
  onblur={onWindowBlur}
/>

<!-- The stage: whatever room the parent gives it. The frame and its caption are one centred group,
     so the caption sits right under the picture rather than at the foot of the stage. -->
<div
  class="flex min-h-0 w-full flex-1 flex-col items-center justify-center"
  bind:clientWidth={stageWidth}
  bind:clientHeight={stageHeight}
>
  {#if videoFailed}
    <LoadErrorState
      variant="empty"
      title="The video could not be played."
      detail="Check your connection and try again."
      onRetry={retryVideo}
    />
  {:else if housing}
    <div bind:this={housingEl} class="shrink-0">
      {@render housing({
        screen: picture,
        playing: isPlaying,
        expanded,
        toggleFullscreen,
        lyricsVisible,
        lyricsAvailability: lyricsKey,
        toggleLyrics: () => onToggleLyrics?.()
      })}
    </div>
  {:else}
    {@render picture()}
  {/if}
  {#if shownCaption && !videoFailed}
    <div class="w-full shrink-0 pt-3" bind:offsetHeight={captionHeight}>
      {@render shownCaption()}
    </div>
  {/if}
</div>

{#snippet picture()}
  <!-- `dark` on the frame: the chrome sits on a black letterbox, so the shared Scrubber/glyph
         tokens resolve to their dark values whatever the surroundings. In a housing the frame is
         the housing's screen (the skin styles it by its `data-kit`), until it goes fullscreen. -->
  <div
    bind:this={frameEl}
    use:modalContain={expanded}
    data-kit={housing && !expanded ? 'display-screen' : undefined}
    data-mh-video-frame={housing ? '' : undefined}
    data-drag-ignore={expanded || undefined}
    class={cn(
      'group dark relative overflow-hidden bg-black focus-visible:outline-hidden',
      expanded
        ? 'fixed inset-0 z-[80] flex size-full items-center justify-center rounded-none'
        : housing
          ? 'shrink-0'
          : 'shrink-0 rounded-xl shadow-[0_24px_60px_rgb(0_0_0/0.5)]'
    )}
    style:width={expanded ? undefined : `${fit.width}px`}
    style:height={expanded ? undefined : `${fit.height}px`}
    onpointerleave={(e) => {
      if (e.pointerType === 'mouse' && scrub === null && !chromePinned) hideControls();
    }}
    role={expanded ? 'dialog' : 'presentation'}
    aria-modal={expanded ? 'true' : undefined}
    aria-labelledby={expanded ? fullscreenTitleId : undefined}
  >
    <!-- Muted on purpose: the player's audio element carries the sound, in sync. -->
    <video
      bind:this={videoEl}
      src={streamUrl ?? getSongVideoStreamUrl(songId)}
      muted
      playsinline
      preload="auto"
      class="size-full object-contain"
      onloadedmetadata={readRatio}
      onresize={readRatio}
      onloadstart={() => (buffering = true)}
      onloadeddata={() => {
        videoLoadRetries = 0;
        buffering = false;
      }}
      onwaiting={() => (buffering = true)}
      onseeking={() => (buffering = true)}
      onseeked={() => (buffering = false)}
      onplaying={() => (buffering = false)}
      oncanplay={() => (buffering = false)}
      onplay={onVideoPlay}
      onpause={onVideoPause}
      onerror={onVideoError}
      use:releaseMedia
    >
      {#if activeTrackUrl}
        {#key activeTrackUrl}
          <track
            bind:this={trackEl}
            kind="captions"
            label="Captions"
            srclang={captionsLang}
            src={activeTrackUrl}
          />
        {/key}
      {/if}
    </video>

    <!-- The picture's own layer under the chrome: click, tap, double-tap and hold land here. -->
    <button
      bind:this={pictureEl}
      type="button"
      class={cn(
        'absolute inset-0 z-0 touch-manipulation select-none [-webkit-touch-callout:none]',
        mediaFocusRingInsetClass,
        controlsVisible ? 'cursor-pointer' : 'cursor-none'
      )}
      onpointerdown={onPicturePointerDown}
      onpointermove={onPicturePointerMove}
      onpointerup={onPicturePointerEnd}
      onpointercancel={onPicturePointerEnd}
      onpointerleave={onPicturePointerEnd}
      oncontextmenu={(e) => {
        if (lastPointerType !== 'mouse' || holding) e.preventDefault();
      }}
      onclick={onPictureClick}
      ondblclick={onPictureDblClick}
      aria-label={isCurrentSong ? 'Toggle playback' : 'Play this song'}
    ></button>

    {#if lyricsVisible && lyricsOverlay && !nativeCaptions}
      <div
        class={cn(
          'mh-video-lyrics-scrim pointer-events-none absolute inset-x-0 bottom-0 z-[1] flex max-h-[55%] flex-col px-4 pt-4 pb-3 text-white transition-[bottom] duration-200 sm:px-6 sm:pt-6 sm:pb-6',
          controlsVisible && (expanded ? 'bottom-28' : 'bottom-14')
        )}
      >
        {@render lyricsOverlay()}
      </div>
    {/if}

    {#if pipActive}
      <span
        class="text-subheadline pointer-events-none absolute inset-0 z-0 flex items-center justify-center bg-black text-white"
      >
        Playing in picture-in-picture
      </span>
    {:else if !isPlaying}
      <span
        class="pointer-events-none absolute inset-0 z-0 flex flex-col items-center justify-center gap-2 bg-black/40"
      >
        <span class="flex size-14 items-center justify-center rounded-full bg-white/90 shadow-lg">
          <Play class="ml-0.5 size-6 text-black" fill="currentColor" />
        </span>
        {#if !isCurrentSong}
          <span class="text-footnote text-foreground font-medium">
            Play this song to watch in sync
          </span>
        {/if}
      </span>
    {:else if controlsVisible && !holding}
      <!-- On a touch screen the tap that shows the controls cannot also pause, so the middle gets
           the pause button, as on YouTube's phone player. A mouse clicks the picture instead. -->
      <button
        type="button"
        class={cn(
          'absolute top-1/2 left-1/2 z-10 hidden size-14 -translate-x-1/2 -translate-y-1/2 items-center justify-center rounded-full bg-black/55 text-white pointer-coarse:flex',
          mediaFocusRingClass
        )}
        onclick={() => togglePlayback()}
        aria-label="Pause"
      >
        <Pause class="size-7" fill="currentColor" />
      </button>
    {/if}

    {#if clipOver && isCurrentSong}
      <span
        class={cn(
          'text-caption-1 text-foreground absolute right-3 z-10 rounded-full bg-black/70 px-2.5 py-1',
          controlsVisible ? (expanded ? 'bottom-28' : 'bottom-16') : 'bottom-3'
        )}
      >
        Clip ended — song continues
      </span>
    {/if}

    <VideoOsd
      volume={volumeHint}
      skip={skipHint}
      {holding}
      loading={spinnerShown}
      {resumedAt}
      visible={controlsVisible}
      onStartOver={startOver}
      onDismiss={dismissResume}
      onFocusChange={onOsdFocusChange}
      onHoverChange={onOsdHoverChange}
    />

    {#if expanded}
      <!-- Fullscreen title card, so the frame still says what is playing once the app is hidden. -->
      <div
        class={cn(
          'pointer-events-none absolute inset-x-0 top-0 z-10 bg-linear-to-b from-black/70 to-transparent pt-[max(1rem,env(safe-area-inset-top))] pr-16 pb-10 pl-5 transition-opacity duration-200',
          controlsVisible ? 'opacity-100' : 'opacity-0'
        )}
      >
        <h2 id={fullscreenTitleId} class="text-headline text-foreground truncate">{title}</h2>
        <p class="text-subheadline text-muted-foreground truncate">{artist}</p>
      </div>
    {/if}

    <VideoControlBar
      bind:this={controlBar}
      {expanded}
      visible={controlsVisible}
      isCurrent={isCurrentSong}
      playing={isPlaying}
      {playback}
      {fallbackDuration}
      duration={effectiveDuration}
      previewSrc={streamUrl ?? getSongVideoStreamUrl(songId)}
      offsetS={offsetMs / 1000}
      {syncedLyrics}
      lyrics={onToggleLyrics && (!housing || expanded)
        ? { visible: lyricsVisible, availability: lyricsKey, toggle: onToggleLyrics }
        : null}
      pip={pipSupported ? { active: pipActive, toggle: togglePip } : null}
      onToggleFullscreen={!housing || expanded ? toggleFullscreen : null}
      onTogglePlayback={togglePlayback}
      {onScrub}
      onFocusChange={onBarFocusChange}
    />
  </div>
{/snippet}

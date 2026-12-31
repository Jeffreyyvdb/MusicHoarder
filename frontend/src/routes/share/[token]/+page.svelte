<script lang="ts">
  import { page } from '$app/state';
  import {
    Airplay,
    AlertCircle,
    ChevronRight,
    Ellipsis,
    ListMusic,
    Loader2,
    MessageCircle,
    MessageSquareQuote,
    MonitorPlay,
    Music,
    Video,
    VideoOff
  } from '@lucide/svelte';
  import { untrack, type Component, type Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import type { VideoHousing } from '#lib/components/file-browser/VideoWatchTab.svelte';
  import NowPlayingModeButton from '#lib/components/file-browser/now-playing/NowPlayingModeButton.svelte';
  import {
    coverDimAlpha,
    DIM_UNKNOWN
  } from '#lib/components/file-browser/now-playing/cover-dim.ts';
  import {
    mediaPress,
    type MediaAvailability
  } from '#lib/components/file-browser/now-playing/media-availability.ts';
  import { toast } from 'svelte-sonner';
  import { Toaster } from '#lib/components/ui/sonner/index.ts';
  import type { Stage } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import VideoBackdrop, { type VideoBackdropSource } from '#lib/components/v2/VideoBackdrop.svelte';
  import { formatOf } from '#lib/audio-formats.ts';
  import { DYNAMIC_TYPE_CHANGE, dynamicTypeScale } from '#lib/dynamic-type.ts';
  import { formatCount, formatDuration } from '#lib/formatters.ts';
  import {
    claimHardwareSkin,
    mediaAppearance,
    provideHardwareSkin,
    skinHousing,
    skinLook
  } from '#lib/hardware/hardware-mode.svelte.ts';
  import { SKIN_STYLESHEET_HREF } from '#lib/hardware/skin-stylesheet.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import { canTogglePlaybackWithSpace } from '#lib/keyboard.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { themeSurface } from '#lib/stores/theme-surface.svelte.ts';
  import { videoBackdropPrefs } from '#lib/stores/video-backdrop-prefs.svelte.ts';
  import { offersChats } from '#lib/native/ios-limits.ts';
  import { trackEvent } from '#lib/analytics/umami.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';
  import {
    classifyShareLoadError,
    externalReferrer,
    fetchChatShareContext,
    fetchShareLyrics,
    fetchSharePayload,
    reportSharePlay,
    reportShareVisit,
    shareCoverUrl,
    shareOpenEventData,
    sharePlayEventData,
    shareStreamUrl,
    shareVideoStreamUrl,
    type ShareLoadErrorKind,
    type ShareLyrics,
    type SharePayload,
    type ShareTrack
  } from '#lib/share-client.ts';
  import {
    createShareAudioController,
    type ShareAudioTrack
  } from './share-audio-controller.svelte.ts';
  import ShareButton from './ShareButton.svelte';
  import ShareCover from './ShareCover.svelte';
  import type { QueuePreviewEntry } from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';
  import ShareNowPlayingShell from './ShareNowPlayingShell.svelte';
  import ShareTransport from './ShareTransport.svelte';
  import type { PageProps } from './$types';

  const { data }: PageProps = $props();

  const controller = createShareAudioController();
  $effect(() => () => controller.destroy());

  let retriedState = $state<{
    token: string;
    payload: SharePayload | null;
    errorKind: ShareLoadErrorKind | null;
  } | null>(null);
  const payload = $derived(
    retriedState && retriedState.token === data.token ? retriedState.payload : data.payload
  );
  const errorKind = $derived(
    retriedState && retriedState.token === data.token ? retriedState.errorKind : data.errorKind
  );
  const tracks = $derived(payload?.tracks ?? []);
  const isPlaylistShare = $derived(payload?.scope === 'Playlist');
  // A one-track album/playlist has no tracklist or queue to shuffle, so treat multi-track shares as collection UI.
  const isAlbumShare = $derived(tracks.length > 1);
  const tracksById = $derived(new Map(tracks.map((t) => [t.id, t])));

  // The track whose art/metadata/lyrics/video the player is presenting. Starts at the shared song
  // (or first playlist track) and follows playback as this share's queue advances.
  let followedId = $state<number | null>(null);
  const activeId = $derived(followedId ?? payload?.sharedSongId ?? tracks[0]?.id ?? -1);
  const activeTrack = $derived(tracks.find((t) => t.id === activeId) ?? tracks[0]);

  $effect(() => {
    const song = controller.currentSong;
    const playingId = song?.id;
    if (
      playingId != null &&
      song?.streamUrl === shareStreamUrl(data.token, playingId) &&
      tracks.some((t) => t.id === playingId)
    ) {
      followedId = playingId;
    }
  });

  // SPEC-01: when the person who shared this link had hardware mode on, present the share page in
  // SPEC-01 too (MH-1 console, MH-2 video monitor, CRT backdrop) without unlocking or persisting
  // it into the visitor's own localStorage. Context handles SSR first paint (paired with
  // hooks.server.ts hoisting `data-mh-skin="hardware"` onto <html>); the browser effect keeps the
  // document attribute, haptics and theme-color active until navigation away.
  const forcedHardware = $derived(payload?.skin === 'hardware');
  provideHardwareSkin(() => forcedHardware);
  $effect(() => (forcedHardware ? claimHardwareSkin() : undefined));

  // What the owner's Share links page counts: this open, once per page load, and the first time
  // each track actually plays. Effects run only in the browser, so the server render a link-preview
  // crawler fetches reports nothing. The server drops the owner's own visits, bots and repeats.
  // The same two moments go to Umami (when the instance has it) as named events, so its dashboard
  // shows which song was opened rather than only a page view of an opaque token URL.
  let reportedVisitFor: string | null = null;
  let chatContext = $state<{ conversationId: string; ownerName: string } | null>(null);
  const reportedPlays = new Set<number>();
  $effect(() => {
    if (!payload || reportedVisitFor === data.token) return;
    reportedVisitFor = data.token;
    reportedPlays.clear();
    const token = data.token;
    // Signed in to this MusicHoarder? The open just put this in your chat with whoever shared it;
    // say so, with the way there. An anonymous visitor's check is a quiet 401.
    void reportShareVisit(token, externalReferrer(document.referrer, location.origin))
      .then(() => (offersChats() ? fetchChatShareContext(token) : null))
      .then((context) => {
        if (data.token === token) chatContext = context;
      });
    trackEvent('share-open', shareOpenEventData(payload));
  });
  $effect(() => {
    const song = controller.isPlaying ? controller.currentSong : null;
    const playingId = song?.id;
    if (playingId == null || reportedPlays.has(playingId)) return;
    if (song?.streamUrl !== shareStreamUrl(data.token, playingId)) return;
    reportedPlays.add(playingId);
    reportSharePlay(data.token, playingId);
    const track = tracks.find((t) => t.id === playingId);
    if (payload && track) trackEvent('share-play', sharePlayEventData(payload, track));
  });

  // ── Display metadata ────────────────────────────────────────────────────────
  const wide = new MediaQuery('(min-width: 1024px)');
  const reduceMotion = new MediaQuery('(prefers-reduced-motion: reduce)');
  const showVideoBackdropToggle = $derived(Boolean(activeTrack?.hasVideo) && !reduceMotion.current);
  const surface = $derived(skinLook('bg-black', 'bg-background', forcedHardware));

  const albumArtist = $derived(
    isPlaylistShare
      ? (activeTrack?.artist ?? 'Unknown artist')
      : (payload?.album.artist ?? activeTrack?.artist ?? 'Unknown artist')
  );
  const displayArtist = $derived(activeTrack?.artist ?? albumArtist);
  const albumTitle = $derived(
    isPlaylistShare
      ? (payload?.playlist?.title ?? 'Playlist')
      : (payload?.album.title ?? activeTrack?.title ?? '')
  );
  const albumLabel = $derived(
    isPlaylistShare
      ? (payload?.playlist?.title ?? '')
      : [payload?.album.title, payload?.album.year].filter(Boolean).join(' · ')
  );

  const coverUrl = $derived(
    activeTrack?.hasCoverArt ? shareCoverUrl(data.token, activeTrack.id) : null
  );
  const ambientUrl = $derived(
    activeTrack?.hasCoverArt ? shareCoverUrl(data.token, activeTrack.id, 600) : null
  );
  // Absolute URL for link-preview crawlers (og:image must not be relative).
  const ogImage = $derived(coverUrl ? new URL(coverUrl, page.url.origin).href : null);
  const pageTitle = $derived(
    payload && activeTrack
      ? isPlaylistShare
        ? (payload.playlist?.title ?? 'Playlist')
        : isAlbumShare
          ? `${payload.album.title ?? 'Album'} — ${albumArtist}`
          : `${activeTrack.title} — ${displayArtist}`
      : 'Shared music'
  );

  let dimAlpha = $state(DIM_UNKNOWN);
  $effect(() => {
    const url = ambientUrl;
    let cancelled = false;
    void coverDimAlpha(url).then((alpha) => {
      if (!cancelled) dimAlpha = alpha;
    });
    return () => {
      cancelled = true;
    };
  });

  let largeType = $state(dynamicTypeScale() > 1.2);
  $effect(() => {
    const onChange = () => (largeType = dynamicTypeScale() > 1.2);
    window.addEventListener(DYNAMIC_TYPE_CHANGE, onChange);
    return () => window.removeEventListener(DYNAMIC_TYPE_CHANGE, onChange);
  });

  const activeDurationSeconds = $derived(
    activeTrack?.durationMs ? activeTrack.durationMs / 1000 : 0
  );
  const LOSSLESS = new Set(['FLAC', 'ALAC', 'WAV', 'AIFF', 'AIF', 'APE', 'WV']);
  const ext = $derived((activeTrack?.extension ?? '').replace(/^\./, '').toUpperCase());
  const formatCapsule = $derived(
    ext
      ? LOSSLESS.has(ext) || !activeTrack?.bitRate
        ? ext
        : `${ext} ${activeTrack.bitRate}`
      : null
  );
  const metaLine = $derived(
    [
      ext ? (activeTrack?.bitRate ? `${ext} ${activeTrack.bitRate}` : ext) : null,
      formatDuration(activeDurationSeconds > 0 ? activeDurationSeconds : null),
      activeTrack?.hasSyncedLyrics ? 'Synced lyrics' : null
    ]
      .filter((part) => part && part !== '—')
      .join(' · ')
  );

  // ── Playback ────────────────────────────────────────────────────────────────
  function toShareAudioTrack(track: ShareTrack): ShareAudioTrack {
    return {
      id: track.id,
      title: track.title,
      artist: track.artist ?? (isPlaylistShare ? 'Unknown artist' : albumArtist),
      streamUrl: shareStreamUrl(data.token, track.id),
      coverUrl: track.hasCoverArt ? shareCoverUrl(data.token, track.id) : null,
      album: isPlaylistShare ? (payload?.playlist?.title ?? null) : (payload?.album.title ?? null),
      format: formatOf(track.extension),
      durationSeconds: track.durationMs ? track.durationMs / 1000 : null
    };
  }

  const isCurrentlyLoaded = $derived(
    activeTrack != null &&
      controller.currentSong?.id === activeTrack.id &&
      controller.currentSong?.streamUrl === shareStreamUrl(data.token, activeTrack.id)
  );
  const isCurrentlyPlaying = $derived(isCurrentlyLoaded && controller.isPlaying);
  const artPlaying = $derived(!isCurrentlyLoaded || controller.isPlaying);

  let prePlayShuffle = $state(false);
  $effect(() => {
    void data.token;
    prePlayShuffle = false;
  });
  const isShuffleActive = $derived(isCurrentlyLoaded ? controller.shuffle : prePlayShuffle);
  const activeTrackIndex = $derived(
    activeTrack ? tracks.findIndex((t) => t.id === activeTrack.id) : -1
  );

  function playTrack(track: ShareTrack, startTimeSeconds?: number) {
    const queue = tracks.map(toShareAudioTrack);
    const shuffle = isAlbumShare ? isShuffleActive : false;
    void controller.playTrack(toShareAudioTrack(track), queue, {
      shuffle,
      startTimeSeconds
    });
  }

  function handlePlayToggle() {
    if (!activeTrack) return;
    if (isCurrentlyLoaded) {
      controller.togglePlay();
      return;
    }
    playTrack(activeTrack);
  }

  function handleSeek(seconds: number) {
    if (!activeTrack) return;
    if (isCurrentlyLoaded) {
      controller.seek(seconds);
      return;
    }
    playTrack(activeTrack, seconds);
  }

  function handlePrePlayShuffleToggle() {
    if (!isAlbumShare) return;
    prePlayShuffle = !prePlayShuffle;
  }

  function handlePrePlayPrevious() {
    if (!isAlbumShare || !activeTrack) return;
    const prev = activeTrackIndex > 0 ? tracks[activeTrackIndex - 1] : activeTrack;
    playTrack(prev);
  }

  function handlePrePlayNext() {
    if (!isAlbumShare || !activeTrack) return;
    if (prePlayShuffle) {
      const others = tracks.filter((t) => t.id !== activeTrack.id);
      const picked = others[Math.floor(Math.random() * others.length)] ?? activeTrack;
      playTrack(picked);
      return;
    }
    const next = activeTrackIndex >= 0 ? tracks[activeTrackIndex + 1] : undefined;
    if (next) playTrack(next);
  }

  // Spacebar toggles playback on the share route (both pre-play and loaded) using the shared
  // guard so interactive controls, menus, and capture-phase video watch mode keep ownership.
  $effect(() => {
    if (!payload || !activeTrack) return;
    function onKeydown(e: KeyboardEvent) {
      if (!canTogglePlaybackWithSpace(e)) return;
      e.preventDefault();
      handlePlayToggle();
    }
    window.addEventListener('keydown', onKeydown);
    return () => window.removeEventListener('keydown', onKeydown);
  });

  let retryingShare = $state(false);
  async function retryShareLoad() {
    if (retryingShare) return;
    retryingShare = true;
    const token = data.token;
    try {
      const nextPayload = await fetchSharePayload(fetch, token);
      if (data.token === token) {
        retriedState = { token, payload: nextPayload, errorKind: null };
      }
    } catch (error) {
      if (data.token === token) {
        retriedState = { token, payload: null, errorKind: classifyShareLoadError(error) };
      }
    } finally {
      retryingShare = false;
    }
  }

  // ── Video (backdrop + watch mode) ───────────────────────────────────────────
  const shareVideo = $derived<VideoBackdropSource>({
    playable: Boolean(activeTrack?.hasVideo),
    songId: activeTrack?.id ?? null,
    offsetMs: activeTrack?.videoOffsetMs ?? 0,
    generation: 0,
    info: activeTrack?.hasVideo
      ? {
          status: 'Ready',
          durationSeconds: activeTrack.videoDurationSeconds ?? null,
          letterbox: activeTrack.videoLetterbox ?? null,
          pillarbox: activeTrack.videoPillarbox ?? null
        }
      : null
  });
  let videoShowing = $state(false);

  $effect(() => (payload && activeTrack ? themeSurface.claimMedia() : undefined));
  $effect(() => (payload && activeTrack && videoShowing ? themeSurface.claimTv() : undefined));

  // ── Lyrics ──────────────────────────────────────────────────────────────────
  let lyrics = $state<ShareLyrics | null>(null);
  let lyricsForKey = $state<string | null>(null);
  let lyricsLoading = $state(false);
  let lyricsError = $state(false);
  let lyricsAttempt = $state(0);
  let lyricsReqSeq = 0;

  const activeLyricsKey = $derived(activeTrack ? `${data.token}:${activeTrack.id}` : null);

  $effect(() => {
    void lyricsAttempt;
    const track = activeTrack;
    const key = activeLyricsKey;
    if (!track || !key || lyricsForKey === key) return;
    if (!track.hasSyncedLyrics && !track.hasPlainLyrics) {
      lyricsReqSeq += 1;
      lyrics = null;
      lyricsError = false;
      lyricsLoading = false;
      lyricsForKey = key;
      return;
    }
    const seq = ++lyricsReqSeq;
    const token = data.token;
    lyrics = null;
    lyricsError = false;
    lyricsLoading = true;
    fetchShareLyrics(token, track.id)
      .then((result) => {
        if (seq !== lyricsReqSeq) return;
        lyrics = result;
        lyricsError = false;
        lyricsForKey = key;
      })
      .catch(() => {
        if (seq !== lyricsReqSeq) return;
        lyrics = null;
        lyricsError = true;
        lyricsForKey = key;
      })
      .finally(() => {
        if (seq === lyricsReqSeq) lyricsLoading = false;
      });
  });

  function retryLyrics() {
    lyricsForKey = null;
    lyricsError = false;
    lyricsAttempt += 1;
  }

  const lyricsReady = $derived(
    lyrics !== null && activeLyricsKey !== null && lyricsForKey === activeLyricsKey
  );

  let lastShareLyricsStatus: 'loading' | 'error' | null = null;
  $effect(() => {
    const showingShareLyricsFallback =
      content === 'lyrics' && Boolean(activeTrack) && !activeTrack?.isInstrumental && !lyricsReady;
    const nextStatus = !showingShareLyricsFallback
      ? null
      : lyricsLoading
        ? 'loading'
        : lyricsError
          ? 'error'
          : null;
    if (nextStatus !== lastShareLyricsStatus) {
      if (nextStatus === 'loading') {
        liveAnnouncer.announce('Loading lyrics…', {
          politeness: 'polite',
          channel: 'share-lyrics-load'
        });
      } else if (nextStatus === 'error') {
        liveAnnouncer.announce('Couldn’t load lyrics.', {
          politeness: 'assertive',
          channel: 'share-lyrics-error'
        });
      }
      lastShareLyricsStatus = nextStatus;
    }
  });
  let showSyncedLyrics = $state(true);
  const lyricsDoc: LyricsDoc = {
    get showSynced() {
      return showSyncedLyrics;
    },
    get synced() {
      return lyricsReady ? (lyrics?.synced ?? undefined) : undefined;
    },
    get plain() {
      return lyricsReady ? (lyrics?.plain ?? undefined) : undefined;
    },
    get loadState() {
      return 'idle' as const;
    },
    get hasSynced() {
      return Boolean(this.synced) || Boolean(activeTrack?.hasSyncedLyrics);
    },
    get hasPlain() {
      return Boolean(this.plain) || Boolean(activeTrack?.hasPlainLyrics);
    },
    get hasAny() {
      return this.hasSynced || this.hasPlain;
    },
    get status() {
      return activeTrack?.isInstrumental ? ('Instrumental' as const) : ('Fetched' as const);
    },
    get provenance() {
      return lyricsReady ? (lyrics?.lyricsProvenance ?? null) : null;
    },
    get syncStatus() {
      return null;
    },
    get syncIssue() {
      return null;
    },
    get origin() {
      return 'lrclib' as const;
    },
    get geniusSongId() {
      return null;
    },
    get sourceLabel() {
      return 'LRCLIB';
    },
    recheckError: null,
    recheckRetryable: false,
    get recheckState() {
      return 'idle' as const;
    },
    get verifyState() {
      return 'idle' as const;
    },
    get verifyMessage() {
      return null;
    },
    get canToggleSynced() {
      return Boolean(this.synced) && Boolean(this.plain);
    },
    setShowSynced(value: boolean) {
      showSyncedLyrics = value;
    },
    syncToSong() {},
    retry() {},
    async recheck() {
      return { status: 'skipped' as const };
    },
    async verifyTiming() {}
  };

  let lyricsView = $state<'original' | 'pronunciation' | 'translation'>('original');
  const lyricsViewItems: { value: typeof lyricsView; label: string }[] = [
    { value: 'original', label: 'Original' },
    { value: 'pronunciation', label: 'Pronunciation' },
    { value: 'translation', label: 'Translation' }
  ];
  $effect(() => {
    void activeTrack?.id;
    lyricsView = 'original';
  });
  const hasShareTranslation = $derived(
    Boolean(
      lyricsReady &&
      (lyrics?.romanizedSynced ??
        lyrics?.romanizedPlain ??
        lyrics?.translatedSynced ??
        lyrics?.translatedPlain)
    )
  );
  const secondarySynced = $derived.by(() => {
    if (!hasShareTranslation) return undefined;
    if (lyricsView === 'pronunciation') return lyrics?.romanizedSynced ?? undefined;
    if (lyricsView === 'translation') return lyrics?.translatedSynced ?? undefined;
    return undefined;
  });
  const secondaryPlain = $derived.by(() => {
    if (!hasShareTranslation) return undefined;
    if (lyricsView === 'pronunciation') return lyrics?.romanizedPlain ?? undefined;
    if (lyricsView === 'translation') return lyrics?.translatedPlain ?? undefined;
    return undefined;
  });

  // ── Modes (mirrors TrackPanel: artwork, lyrics, video, lyrics-video, queue) ─
  type ShareMode = 'player' | 'artwork' | 'lyrics' | 'video' | 'lyrics-video' | 'queue';
  let mode = $state<ShareMode>('player');

  const hasLyrics = $derived(
    activeTrack != null &&
      (activeTrack.hasSyncedLyrics || activeTrack.hasPlainLyrics || activeTrack.isInstrumental)
  );
  const lyricsState = $derived<MediaAvailability>(hasLyrics ? 'ready' : 'none');
  const videoState = $derived<MediaAvailability>(activeTrack?.hasVideo ? 'ready' : 'none');
  const lyricsWhy = $derived(activeTrack?.isInstrumental ? 'instrumental' : 'none for this song');

  // If the album advances to a track without lyrics or video, fall back cleanly.
  $effect(() => {
    const id = activeTrack?.id;
    void id;
    const current = untrack(() => mode);
    if (!hasLyrics && (current === 'lyrics' || current === 'lyrics-video')) {
      mode = current === 'lyrics-video' && activeTrack?.hasVideo ? 'video' : 'player';
    } else if (!activeTrack?.hasVideo && (current === 'video' || current === 'lyrics-video')) {
      mode = current === 'lyrics-video' && hasLyrics ? 'lyrics' : 'player';
    }
  });

  const content = $derived<ShareMode>(
    mode === 'artwork'
      ? 'player'
      : wide.current && mode === 'player'
        ? hasLyrics
          ? 'lyrics'
          : activeTrack?.hasVideo
            ? 'video'
            : isAlbumShare
              ? 'queue'
              : 'player'
        : mode
  );
  const stage = $derived<Stage>(
    content === 'player' || content === 'artwork'
      ? null
      : content === 'lyrics-video'
        ? 'video'
        : content
  );
  const videoWatching = $derived(
    (content === 'video' || content === 'lyrics-video') && Boolean(activeTrack?.hasVideo)
  );

  function toggleMode(target: ShareMode) {
    if (target === 'lyrics' || target === 'video') {
      if (content === 'lyrics-video') mode = target === 'lyrics' ? 'video' : 'lyrics';
      else if (
        (target === 'lyrics' && content === 'video') ||
        (target === 'video' && content === 'lyrics')
      )
        mode = 'lyrics-video';
      else mode = content === target ? 'artwork' : target;
    } else {
      mode = content === target ? 'artwork' : target;
    }
  }

  function pressLyrics() {
    if (mediaPress(lyricsState, content === 'lyrics' || content === 'lyrics-video') === 'toggle')
      toggleMode('lyrics');
    else toast('No lyrics for this song');
  }

  function pressVideo() {
    if (mediaPress(videoState, content === 'video' || content === 'lyrics-video') === 'toggle')
      toggleMode('video');
    else toast('No music video for this song');
  }

  const queuePreview = $derived.by<QueuePreviewEntry[]>(() => {
    if (!activeTrack) return [];
    // Once this share is loaded in the player, always mirror the live queue (including an empty
    // slice at the end of a shuffled queue) rather than inventing phantom tracks from album order.
    if (isCurrentlyLoaded) {
      return controller.upNext.slice(0, wide.current ? 5 : 3).map((entry, index) => {
        const match = tracksById.get(entry.id);
        return {
          id: entry.id,
          title: entry.title,
          artist: entry.artist,
          durationSeconds: match?.durationMs ? match.durationMs / 1000 : null,
          onSelect: () => controller.skipToInQueue(index)
        };
      });
    }
    if (!isAlbumShare) return [];
    const idx = tracks.findIndex((t) => t.id === activeTrack.id);
    const rest = idx >= 0 ? tracks.slice(idx + 1) : [];
    return rest.slice(0, wide.current ? 5 : 3).map((t) => ({
      id: t.id,
      title: t.title,
      artist: t.artist ?? albumArtist,
      durationSeconds: t.durationMs ? t.durationMs / 1000 : null,
      onSelect: () => playTrack(t)
    }));
  });

  const hasLyricsMenu = $derived(hasShareTranslation || lyricsDoc.canToggleSynced);

  type ShareMoreMenuProps = {
    open?: boolean;
    hasLyricsMenu: boolean;
    viewerDoc: typeof lyricsDoc;
    showTranslation: boolean;
    lyricsView: typeof lyricsView;
    onLyricsViewChange: (v: typeof lyricsView) => void;
    onShowLyrics: () => void;
    hasVideo: boolean;
    playback?: SharePlaybackBridge;
  };
  let ShareMoreMenu = $state.raw<Component<ShareMoreMenuProps> | null>(null);
  let moreMenuOpen = $state(false);
  let moreMenuLoading = $state(false);

  function openMoreMenu() {
    if (ShareMoreMenu) {
      moreMenuOpen = true;
      return;
    }
    if (moreMenuLoading) return;
    moreMenuLoading = true;
    void import('./ShareMoreMenuContent.svelte')
      .then((mod) => {
        ShareMoreMenu = mod.default;
        moreMenuOpen = true;
      })
      .catch(() => {
        toast.error("Couldn't load the menu. Check your connection and try again.");
      })
      .finally(() => {
        moreMenuLoading = false;
      });
  }

  // Over the full-bleed share player on a phone a top toast would sit on the top bar; start below
  // it when the media surface is active.
  const toastMobileTop = $derived(
    themeSurface.media
      ? 'calc(76px + env(safe-area-inset-top))'
      : 'calc(16px + env(safe-area-inset-top))'
  );
</script>

<svelte:head>
  <title>{pageTitle}</title>
  <meta name="robots" content="noindex" />
  {#if forcedHardware}
    <link
      rel="stylesheet"
      href={SKIN_STYLESHEET_HREF}
      data-mh-skin-css=""
      data-mh-share-skin="hardware"
    />
  {/if}
  {#if payload && activeTrack}
    <meta property="og:type" content={isPlaylistShare ? 'music.playlist' : 'music.song'} />
    <meta property="og:title" content={pageTitle} />
    <meta
      property="og:description"
      content={
        isPlaylistShare
          ? `Listen to ${formatCount(tracks.length, 'track')} in this playlist, shared from a MusicHoarder library.`
          : isAlbumShare
            ? `Listen to ${formatCount(tracks.length, 'track')}, shared from a MusicHoarder library.`
            : `Listen to “${activeTrack.title}”, shared from a MusicHoarder library.`
      }
    />
    {#if ogImage}
      <meta property="og:image" content={ogImage} />
    {/if}
  {/if}
</svelte:head>

<Toaster
  position="top-center"
  richColors
  closeButton
  offset={{ top: 'calc(24px + env(safe-area-inset-top))', bottom: 'var(--mh-toast-bottom)' }}
  mobileOffset={{ top: toastMobileTop, bottom: 'var(--mh-toast-bottom)' }}
/>

{#snippet sharedViaLink()}
  <a
    href="/"
    class="text-footnote text-muted-foreground focus-visible:ring-ring pointer-fine:hover:text-foreground inline-flex min-h-11 items-center gap-1 rounded-lg px-3 transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
  >
    <span>Shared via <span class="text-foreground font-medium">MusicHoarder</span></span>
  </a>
{/snippet}

{#snippet chatBanner()}
  {#if chatContext}
    <div class="flex min-w-0 flex-1 justify-center">
      <a
        href={`/chats/${chatContext.conversationId}`}
        class="text-subheadline focus-visible:ring-ring inline-flex min-h-11 min-w-0 items-center gap-1.5 rounded-lg px-3 font-semibold focus-visible:ring-2 focus-visible:outline-hidden pointer-fine:hover:underline"
      >
        <MessageCircle class="text-primary size-4 shrink-0" aria-hidden="true" />
        <span class="truncate">In your chat with {chatContext.ownerName}</span>
        <ChevronRight class="text-muted-foreground size-3.5 shrink-0" aria-hidden="true" />
      </a>
    </div>
  {:else}
    <div class="flex-1"></div>
  {/if}
{/snippet}

{#snippet titleBlock()}
  {#if activeTrack}
    <div class="flex min-w-0 items-center gap-2">
      <div class="min-w-0 flex-1">
        <h1
          class={['text-title-2', largeType ? 'line-clamp-2' : 'truncate']}
          title={activeTrack.title}
        >
          {activeTrack.title}
        </h1>
        <p class="text-body text-muted-foreground truncate">
          {displayArtist}{#if albumLabel}<span aria-hidden="true">—</span>{albumLabel}{/if}
        </p>
      </div>
    </div>
  {/if}
{/snippet}

{#snippet bottomRow()}
  <div class="flex items-center justify-evenly" data-mh-rocker>
    <NowPlayingModeButton
      label="Lyrics"
      icon={MessageSquareQuote}
      active={content === 'lyrics' || content === 'lyrics-video'}
      mediaToggle
      wide={wide.current}
      availability={lyricsState}
      why={lyricsWhy}
      onclick={pressLyrics}
    />
    {#if controller.airPlayAvailable && isCurrentlyLoaded}
      <button
        type="button"
        class="text-muted-foreground focus-visible:ring-ring flex size-11 items-center justify-center rounded-full focus-visible:ring-2 focus-visible:outline-hidden"
        aria-label="AirPlay"
        title="AirPlay"
        onclick={() => controller.showAirPlayPicker()}
      >
        <Airplay class="size-[22px]" />
      </button>
    {/if}
    <NowPlayingModeButton
      label="Video"
      icon={MonitorPlay}
      active={content === 'video' || content === 'lyrics-video'}
      mediaToggle
      wide={wide.current}
      availability={videoState}
      why="none for this song"
      onclick={pressVideo}
    />
    {#if isAlbumShare}
      <NowPlayingModeButton
        label="Tracklist"
        icon={ListMusic}
        active={content === 'queue'}
        wide={wide.current}
        onclick={() => toggleMode('queue')}
      />
    {/if}
  </div>
{/snippet}

{#snippet transport(layout?: Snippet<[Snippet, Snippet, Snippet]>)}
  <ShareTransport
    {controller}
    isActive={isCurrentlyLoaded}
    isPlaying={isCurrentlyPlaying}
    fallbackDuration={activeDurationSeconds}
    onPlayToggle={handlePlayToggle}
    onSeek={handleSeek}
    onPrevious={isAlbumShare ? handlePrePlayPrevious : undefined}
    onNext={
      isAlbumShare && (prePlayShuffle || activeTrackIndex < tracks.length - 1)
        ? handlePrePlayNext
        : undefined
    }
    shuffleActive={prePlayShuffle}
    onShuffleToggle={isAlbumShare ? handlePrePlayShuffleToggle : undefined}
    format={wide.current ? null : formatCapsule}
    {layout}
    media
    shuffle={isAlbumShare}
  />
{/snippet}

{#snippet videoLyrics()}
  {#await
    import('#lib/components/file-browser/now-playing/VideoLyricsOverlay.svelte') then {
      default: VideoLyricsOverlay
    }
  }
    <VideoLyricsOverlay
      doc={lyricsDoc}
      currentTimeMs={isCurrentlyLoaded ? controller.currentTime * 1000 : null}
      {secondarySynced}
      {secondaryPlain}
      loading={
        lyricsLoading ||
        (!lyricsReady &&
          !lyricsError &&
          Boolean(activeTrack?.hasSyncedLyrics || activeTrack?.hasPlainLyrics))
      }
      error={lyricsError}
      onRetry={retryLyrics}
    />
  {/await}
{/snippet}

{#snippet videoHousing(housing: VideoHousing)}
  {#await import('#lib/hardware/HardwareVideo.svelte') then { default: HardwareVideo }}
    <HardwareVideo {housing} />
  {:catch}
    {@render housing.screen()}
  {/await}
{/snippet}

{#snippet modeContent()}
  {#if activeTrack}
    {@const monitor = skinHousing(videoHousing, forcedHardware)}
    {#if content === 'lyrics'}
      <div class={['flex min-h-0 flex-1 flex-col gap-3', !wide.current && 'px-6']}>
        {#if hasShareTranslation}
          <div
            class={[
              'flex shrink-0 flex-col gap-2',
              wide.current ? 'mx-auto w-full max-w-3xl px-1' : 'items-center text-center'
            ]}
          >
            {#await
              import('#lib/components/ui/segmented-control/segmented-control.svelte') then {
                default: SegmentedControl
              }
            }
              <SegmentedControl
                items={lyricsViewItems}
                bind:value={lyricsView}
                label="Lyrics view"
                role="radiogroup"
                class={wide.current ? 'w-auto self-center' : 'max-w-sm'}
              />
            {/await}
          </div>
        {/if}
        <div
          class={[
            'flex min-h-0 flex-1 flex-col [mask-image:linear-gradient(to_bottom,transparent,#000_24px,#000_calc(100%-40px),transparent)] pt-3',
            wide.current && 'mx-auto w-full max-w-3xl'
          ]}
        >
          {#if activeTrack.isInstrumental || lyricsReady}
            <LazyOverlay
              active={content === 'lyrics' && (activeTrack.isInstrumental || lyricsReady)}
              load={() => import('#lib/components/file-browser/LyricsPanel.svelte')}
              keepMounted={false}
              loadingAnnouncement="Loading lyrics…"
              errorAnnouncement="Couldn’t load lyrics."
            >
              {#snippet children(LyricsPanelView)}
                {#key activeTrack.id}
                  <LyricsPanelView
                    variant="theater"
                    readOnly
                    songId={activeTrack.id}
                    doc={lyricsDoc}
                    isInstrumental={activeTrack.isInstrumental}
                    currentTimeMs={isCurrentlyLoaded ? controller.currentTime * 1000 : null}
                    onSeek={(timeMs) => handleSeek(timeMs / 1000)}
                    {secondarySynced}
                    {secondaryPlain}
                  />
                {/key}
              {/snippet}
              {#snippet fallback()}
                <div
                  role="status"
                  aria-live="off"
                  class="text-subheadline text-muted-foreground flex flex-1 items-center justify-center gap-2"
                >
                  <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading lyrics…
                </div>
              {/snippet}
              {#snippet error(retry, info)}
                <div
                  role="alert"
                  aria-live="off"
                  class="flex flex-1 flex-col items-center justify-center gap-3 py-8 text-center"
                >
                  <AlertCircle class="text-destructive-text size-8" aria-hidden="true" />
                  <p class="text-subheadline text-muted-foreground">
                    {info.updateReady ? 'MusicHoarder was updated.' : 'Couldn’t load lyrics.'}
                  </p>
                  <ShareButton
                    class="h-9 px-4 pointer-coarse:h-11"
                    onclick={info.updateReady ? info.reload : retry}
                  >
                    {info.updateReady ? 'Refresh' : 'Retry'}
                  </ShareButton>
                </div>
              {/snippet}
            </LazyOverlay>
          {:else if lyricsLoading}
            <div
              role="status"
              aria-live="off"
              class="text-subheadline text-muted-foreground flex flex-1 items-center justify-center gap-2"
            >
              <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading lyrics…
            </div>
          {:else if lyricsError}
            <div
              role="alert"
              aria-live="off"
              class="flex flex-1 flex-col items-center justify-center gap-3 py-8 text-center"
            >
              <AlertCircle class="text-destructive-text size-8" aria-hidden="true" />
              <p class="text-subheadline text-muted-foreground">Couldn’t load lyrics.</p>
              <ShareButton class="h-9 px-4 pointer-coarse:h-11" onclick={retryLyrics}>
                Retry
              </ShareButton>
            </div>
          {/if}
        </div>
      </div>
    {:else if (content === 'video' || content === 'lyrics-video') && activeTrack.hasVideo}
      <div class={['flex min-h-0 flex-1 flex-col', !wide.current && 'px-4 py-3']}>
        <LazyOverlay
          active={(content === 'video' || content === 'lyrics-video') && activeTrack.hasVideo}
          load={() => import('#lib/components/file-browser/VideoWatchTab.svelte')}
          keepMounted={false}
          loadingAnnouncement="Loading video…"
          errorAnnouncement="Couldn’t load video player."
        >
          {#snippet children(VideoWatchTabView)}
            <VideoWatchTabView
              songId={activeTrack.id}
              streamUrl={shareVideoStreamUrl(data.token, activeTrack.id)}
              isCurrent={isCurrentlyLoaded}
              playback={controller}
              offsetMs={activeTrack.videoOffsetMs ?? 0}
              title={activeTrack.title}
              artist={displayArtist}
              fallbackDuration={activeDurationSeconds}
              housing={monitor}
              lyricsVisible={content === 'lyrics-video'}
              lyricsAvailability={lyricsState}
              onToggleLyrics={pressLyrics}
              lyricsOverlay={videoLyrics}
              syncedLyrics={lyricsDoc.synced}
              {secondarySynced}
              onPlayRequest={handlePlayToggle}
            />
          {/snippet}
          {#snippet fallback()}
            <div
              role="status"
              aria-live="off"
              class="text-subheadline text-muted-foreground flex flex-1 items-center justify-center gap-2"
            >
              <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Loading video…
            </div>
          {/snippet}
          {#snippet error(retry, info)}
            <div
              role="alert"
              aria-live="off"
              class="flex flex-1 flex-col items-center justify-center gap-3 py-8 text-center"
            >
              <AlertCircle class="text-destructive-text size-8" aria-hidden="true" />
              <p class="text-subheadline text-muted-foreground">
                {info.updateReady ? 'MusicHoarder was updated.' : 'Couldn’t load video player.'}
              </p>
              <ShareButton
                class="h-9 px-4 pointer-coarse:h-11"
                onclick={info.updateReady ? info.reload : retry}
              >
                {info.updateReady ? 'Refresh' : 'Retry'}
              </ShareButton>
            </div>
          {/snippet}
        </LazyOverlay>
      </div>
    {:else if content === 'queue' && isAlbumShare}
      <div
        class={[
          'no-scrollbar min-h-0 flex-1 overflow-y-auto overscroll-contain pb-6',
          '[mask-image:linear-gradient(to_bottom,transparent,#000_12px,#000_calc(100%-24px),transparent)]',
          wide.current ? 'pt-0' : 'pt-1'
        ]}
      >
        <div class="flex min-h-11 items-end justify-between gap-3 px-4 pt-2 pb-1.5">
          <h2 class="text-headline md:text-[0.9375rem] md:font-semibold">
            {isPlaylistShare
              ? (payload?.playlist?.title ?? 'Playlist')
              : (payload?.album.title ?? 'Tracklist')}
          </h2>
          {#if isShuffleActive}
            <span class="text-footnote font-medium text-[var(--np-liked,var(--primary))]">
              Shuffled
            </span>
          {/if}
        </div>
        {#if isCurrentlyLoaded && controller.shuffle}
          {@const upNextTracks = controller.upNext}
          <ol aria-label="Tracklist">
            <li class="flex h-16 items-center md:h-14">
              <button
                type="button"
                class="focus-visible:ring-ring flex h-full min-w-0 flex-1 items-center gap-3 rounded-lg bg-[var(--np-fill)] px-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset active:bg-[var(--np-fill)]"
                aria-current="true"
                onclick={handlePlayToggle}
              >
                <span
                  class="text-footnote text-muted-foreground w-6 shrink-0 text-right tabular-nums"
                >
                  {isPlaylistShare
                    ? activeTrackIndex + 1
                    : (activeTrack.trackNumber ?? activeTrackIndex + 1)}
                </span>
                <ShareCover
                  artist={activeTrack.artist ?? (isPlaylistShare ? 'Unknown artist' : albumArtist)}
                  title={albumTitle || activeTrack.title}
                  coverUrl={
                    activeTrack.hasCoverArt ? shareCoverUrl(data.token, activeTrack.id, 160) : null
                  }
                  size={44}
                  corner={6}
                  class="shrink-0 md:size-10!"
                />
                <span class="flex min-w-0 flex-1 flex-col">
                  <span
                    class="text-body truncate font-semibold text-[var(--np-liked,var(--primary))] md:text-sm"
                  >
                    {activeTrack.title}
                  </span>
                  <span class="text-subheadline text-muted-foreground md:text-nav truncate">
                    {activeTrack.artist ?? (isPlaylistShare ? 'Unknown artist' : albumArtist)}
                  </span>
                </span>
                <span class="text-footnote text-muted-foreground shrink-0 tabular-nums">
                  {formatDuration(activeTrack.durationMs ? activeTrack.durationMs / 1000 : null)}
                </span>
              </button>
            </li>
          </ol>
          {#if upNextTracks.length > 0}
            <div class="px-4 pt-4 pb-1.5">
              <h3
                class="text-caption-1 text-muted-foreground font-semibold tracking-wider uppercase"
              >
                Up next
              </h3>
            </div>
            <ol aria-label="Up next">
              {#each upNextTracks as entry, index (`${entry.id}-${index}`)}
                {@const match = tracksById.get(entry.id)}
                <li class="flex h-16 items-center md:h-14">
                  <button
                    type="button"
                    class="focus-visible:ring-ring flex h-full min-w-0 flex-1 items-center gap-3 rounded-lg px-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset active:bg-[var(--np-fill)] pointer-fine:hover:bg-[var(--np-fill)]"
                    onclick={() => controller.skipToInQueue(index)}
                  >
                    <span
                      class="text-footnote text-muted-foreground w-6 shrink-0 text-right tabular-nums"
                    >
                      {isPlaylistShare ? index + 1 : (match?.trackNumber ?? index + 1)}
                    </span>
                    <ShareCover
                      artist={
                        match?.artist ??
                        entry.artist ??
                        (isPlaylistShare ? 'Unknown artist' : albumArtist)
                      }
                      title={albumTitle || entry.title}
                      coverUrl={
                        match?.hasCoverArt ? shareCoverUrl(data.token, match.id, 160) : null
                      }
                      size={44}
                      corner={6}
                      class="shrink-0 md:size-10!"
                    />
                    <span class="flex min-w-0 flex-1 flex-col">
                      <span class="text-body truncate md:text-sm md:font-medium">
                        {entry.title}
                      </span>
                      <span class="text-subheadline text-muted-foreground md:text-nav truncate">
                        {match?.artist ??
                          entry.artist ??
                          (isPlaylistShare ? 'Unknown artist' : albumArtist)}
                      </span>
                    </span>
                    <span class="text-footnote text-muted-foreground shrink-0 tabular-nums">
                      {formatDuration(match?.durationMs ? match.durationMs / 1000 : null)}
                    </span>
                  </button>
                </li>
              {/each}
            </ol>
          {/if}
        {:else}
          <ol aria-label="Tracklist">
            {#each tracks as track, i (track.id)}
              {@const isRowActive = track.id === activeTrack.id}
              <li class="flex h-16 items-center md:h-14">
                <button
                  type="button"
                  class={[
                    'focus-visible:ring-ring flex h-full min-w-0 flex-1 items-center gap-3 rounded-lg px-4 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset active:bg-[var(--np-fill)]',
                    isRowActive && 'bg-[var(--np-fill)]'
                  ]}
                  aria-current={isRowActive ? 'true' : undefined}
                  onclick={() => playTrack(track)}
                >
                  <span
                    class="text-footnote text-muted-foreground w-6 shrink-0 text-right tabular-nums"
                  >
                    {isPlaylistShare ? i + 1 : (track.trackNumber ?? i + 1)}
                  </span>
                  <ShareCover
                    artist={track.artist ?? (isPlaylistShare ? 'Unknown artist' : albumArtist)}
                    title={albumTitle || track.title}
                    coverUrl={track.hasCoverArt ? shareCoverUrl(data.token, track.id, 160) : null}
                    size={44}
                    corner={6}
                    class="shrink-0 md:size-10!"
                  />
                  <span class="flex min-w-0 flex-1 flex-col">
                    <span
                      class={[
                        'text-body truncate md:text-sm md:font-medium',
                        isRowActive && 'font-semibold text-[var(--np-liked,var(--primary))]'
                      ]}
                    >
                      {track.title}
                    </span>
                    <span class="text-subheadline text-muted-foreground md:text-nav truncate">
                      {track.artist ?? (isPlaylistShare ? 'Unknown artist' : albumArtist)}
                    </span>
                  </span>
                  <span class="text-footnote text-muted-foreground shrink-0 tabular-nums">
                    {formatDuration(track.durationMs ? track.durationMs / 1000 : null)}
                  </span>
                </button>
              </li>
            {/each}
          </ol>
        {/if}
      </div>
    {/if}
  {/if}
{/snippet}

{#if !payload || !activeTrack}
  <main
    class="bg-background text-foreground relative flex min-h-dvh flex-col items-center justify-center gap-3 px-6 pt-[env(safe-area-inset-top)] pb-[env(safe-area-inset-bottom)]"
  >
    {#if errorKind === 'transient'}
      <AlertCircle class="text-destructive-text size-10" />
      <h1 class="text-title-3">Couldn’t load this share link</h1>
      <p class="text-subheadline text-muted-foreground max-w-sm text-center">
        MusicHoarder couldn’t be reached right now. Check your connection and try again.
      </p>
      <ShareButton
        class="mt-1 h-9 px-5 pointer-coarse:h-11"
        busy={retryingShare}
        onclick={retryShareLoad}
      >
        {#if retryingShare}
          <Loader2 class="mr-1.5 size-4 animate-spin" />
          Retrying…
        {:else}
          Retry
        {/if}
      </ShareButton>
    {:else}
      <Music class="text-muted-foreground size-10" />
      <h1 class="text-title-3">This link isn’t available</h1>
      <p class="text-subheadline text-muted-foreground max-w-sm text-center">
        The share link doesn’t exist, has expired, or has been revoked by the person who created it.
      </p>
    {/if}
  </main>
{:else}
  <!-- Public share player: the exact same Now Playing surface, video backdrop, watch mode, lyrics,
       and SPEC-01 hardware skin (when the sharer had it on) — read-only, with no mutations. -->
  <div
    data-mh-desk={skinLook(undefined, '', forcedHardware)}
    data-mh-tv-on={videoShowing || undefined}
    class={[
      'mh-np text-foreground fixed inset-0 flex flex-col overflow-hidden pt-[env(safe-area-inset-top)] pr-[env(safe-area-inset-right)] pb-[env(safe-area-inset-bottom)] pl-[env(safe-area-inset-left)]',
      mediaAppearance(forcedHardware),
      surface
    ]}
    style="--mh-content-pad: 0px"
  >
    <VideoBackdrop
      songId={activeTrack.id}
      {ambientUrl}
      {dimAlpha}
      video={shareVideo}
      streamUrl={shareVideoStreamUrl(data.token, activeTrack.id)}
      isCurrent={isCurrentlyLoaded}
      playback={controller}
      blurred={videoWatching}
      bind:showing={videoShowing}
    />

    <div
      class="mh-surface-edges absolute inset-0"
      style="--mh-page-surface: var(--background)"
      aria-hidden="true"
    ></div>

    <main
      class="relative z-10 flex h-full min-h-0 flex-col {videoShowing
        ? '[text-shadow:0_0_4px_rgb(0_0_0/0.6),0_1px_14px_rgb(0_0_0/0.5)]'
        : ''}"
    >
      <ShareNowPlayingShell
        {controller}
        wide={wide.current}
        {stage}
        trackTitle={activeTrack.title}
        trackArtist={displayArtist}
        {albumTitle}
        {coverUrl}
        {isCurrentlyLoaded}
        {isCurrentlyPlaying}
        {artPlaying}
        durationSeconds={activeDurationSeconds > 0 ? activeDurationSeconds : null}
        {metaLine}
        showQueuePreview={isCurrentlyLoaded || isAlbumShare}
        {queuePreview}
        onShowArtwork={() => (mode = 'player')}
        headerLeft={sharedViaLink}
        headerCenter={chatBanner}
        {titleBlock}
        {transport}
        {bottomRow}
        {modeContent}
      >
        {#snippet headerRight()}
          <div class="flex items-center gap-1">
            {#if showVideoBackdropToggle}
              <button
                type="button"
                class="group/backdrop focus-visible:ring-ring relative z-10 inline-flex size-11 shrink-0 items-center justify-center rounded-full bg-transparent transition-colors hover:bg-transparent focus-visible:ring-2 focus-visible:outline-hidden"
                aria-label="Background video"
                title="Background video"
                aria-pressed={videoBackdropPrefs.enabled}
                onclick={() => videoBackdropPrefs.setEnabled(!videoBackdropPrefs.enabled)}
              >
                <span
                  class={[
                    'bg-secondary group-hover/backdrop:bg-secondary-hover flex size-8 items-center justify-center rounded-full transition-colors',
                    videoBackdropPrefs.enabled ? 'text-foreground' : 'text-muted-foreground'
                  ]}
                >
                  {#if videoBackdropPrefs.enabled}
                    <Video class="size-4" aria-hidden="true" />
                  {:else}
                    <VideoOff class="size-4" aria-hidden="true" />
                  {/if}
                </span>
              </button>
            {/if}
            {#if ShareMoreMenu}
              <ShareMoreMenu
                bind:open={moreMenuOpen}
                {hasLyricsMenu}
                viewerDoc={lyricsDoc}
                showTranslation={hasShareTranslation}
                {lyricsView}
                onLyricsViewChange={(v) => (lyricsView = v)}
                onShowLyrics={() => {
                  if (content !== 'lyrics' && content !== 'lyrics-video') mode = 'lyrics';
                }}
                hasVideo={Boolean(activeTrack?.hasVideo)}
                playback={controller}
              />
            {:else}
              <button
                type="button"
                class="group/more focus-visible:ring-ring relative z-10 inline-flex size-11 shrink-0 items-center justify-center rounded-full bg-transparent transition-colors hover:bg-transparent focus-visible:ring-2 focus-visible:outline-hidden aria-expanded:bg-transparent"
                aria-label="More"
                aria-haspopup="menu"
                aria-expanded={moreMenuOpen}
                aria-busy={moreMenuLoading || undefined}
                onclick={openMoreMenu}
                onkeydown={(e) => {
                  if (e.key === 'ArrowDown') {
                    e.preventDefault();
                    openMoreMenu();
                  }
                }}
              >
                <span
                  class="bg-secondary group-hover/more:bg-secondary-hover flex size-8 items-center justify-center rounded-full transition-colors"
                >
                  <Ellipsis class="size-5" />
                </span>
              </button>
            {/if}
          </div>
        {/snippet}
      </ShareNowPlayingShell>
    </main>
  </div>
{/if}

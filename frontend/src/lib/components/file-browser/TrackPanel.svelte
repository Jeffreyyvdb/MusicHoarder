<script lang="ts">
  import { toggleLikeWithToast } from '#lib/library/toggle-like.ts';
  import { setRatingWithToast } from '#lib/library/set-rating.ts';
  import {
    Heart,
    Info,
    ListMusic,
    Loader2,
    MessageSquareQuote,
    MonitorPlay,
    MonitorSpeaker
  } from '@lucide/svelte';
  import { untrack, type Snippet } from 'svelte';
  import { MediaQuery } from 'svelte/reactivity';
  import { page } from '$app/state';
  import { goto } from '$app/navigation';
  import { toast } from 'svelte-sonner';
  import LazyOverlay from '#lib/components/LazyOverlay.svelte';
  import type { LazyOverlayErrorInfo } from '#lib/components/lazy-overlay-controller.ts';
  import { FavouriteButton } from '#lib/components/ui/favourite-button/index.ts';
  import { StarRating } from '#lib/components/ui/star-rating/index.ts';
  import { LoadErrorState } from '#lib/components/ui/load-error-state/index.ts';
  import { SheetStatusNotice } from '#lib/components/ui/sheet-status-notice/index.ts';
  import SongTransport from '#lib/components/file-browser/SongTransport.svelte';
  import type { VideoHousing } from '#lib/components/file-browser/VideoWatchTab.svelte';
  import { skinHousing } from '#lib/hardware/hardware-mode.svelte.ts';
  import AirPlayButton from '#lib/components/file-browser/now-playing/AirPlayButton.svelte';
  import NowPlayingLayout from '#lib/components/file-browser/now-playing/NowPlayingLayout.svelte';
  import NowPlayingModeButton from '#lib/components/file-browser/now-playing/NowPlayingModeButton.svelte';
  import NowPlayingMoreMenu from '#lib/components/file-browser/now-playing/NowPlayingMoreMenu.svelte';
  import NowPlayingSourceLink from '#lib/components/file-browser/now-playing/NowPlayingSourceLink.svelte';
  import { buildQueuePreview } from '#lib/components/file-browser/now-playing/queue-preview.ts';
  import {
    collectQueuePlaylistSongIds,
    formatSaveQueueDescription,
    hasSaveableQueueSong,
    type QueuePlaylistSelection
  } from '#lib/components/file-browser/now-playing/queue-row-actions.ts';
  import ActionSheet from '#lib/components/file-browser/now-playing/ActionSheet.svelte';
  import {
    lyricsAvailability,
    lyricsOnNextSong,
    mediaPress,
    videoAvailability
  } from '#lib/components/file-browser/now-playing/media-availability.ts';
  import type { Stage } from '#lib/components/file-browser/now-playing/mode-motion.ts';
  import DevicePicker from '#lib/components/playback-sync/DevicePicker.svelte';
  import { DEVICE_ICONS } from '#lib/components/playback-sync/device-icons.ts';
  import {
    videoProblem,
    videoSyncLabel,
    type SongVideo
  } from '#lib/components/file-browser/now-playing/song-video.svelte.ts';
  import PlaylistNameSheet from '#lib/components/v2/PlaylistNameSheet.svelte';
  import SharedByBadge from '#lib/components/v2/SharedByBadge.svelte';
  import {
    artistLabelForSong,
    coverUrlForSong,
    toPlayerSong,
    type ApiSong,
    type AlbumSummary
  } from '#lib/api-client.ts';
  import { formatDuration, formatFileSize } from '#lib/formatters.ts';
  import { createAiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
  import { createNowPlayingLyricsDocs } from '#lib/lyrics/now-playing-docs.svelte.ts';
  import { lyricsSourceUrl } from '#lib/lyrics-source.ts';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { shuffleScopes } from '#lib/shuffle-prefs.ts';
  import { playbackSync } from '#lib/stores/playback-sync.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { playlistsStore } from '#lib/stores/playlists.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import { featuresStore } from '#lib/stores/features.svelte.ts';
  import type { DetailMode as RequestedDetailMode } from '#lib/stores/song-detail.svelte.ts';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { cn } from '#lib/utils.ts';
  import { DYNAMIC_TYPE_CHANGE, dynamicTypeScale } from '#lib/dynamic-type.ts';
  import { songFixes } from '#lib/library/song-fixes.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  /**
   * Now Playing's content. One fixed frame whose MIDDLE swaps between modes — `player` (the art
   * and title block), `lyrics`, `video` and `info` — while the transport keeps one home at the
   * bottom (it used to move between tabs, and scroll away on the lyrics tab). Compact (below lg)
   * is the iPhone layout: grabber, ⌄ and ⋯ at the top, the middle, then the scrubber, times,
   * transport and the Lyrics · AirPlay · Video · Info row. lg is two columns: art, title and the
   * transport on the left; lyrics, else the video, info or the compare split on the right — and
   * with neither lyrics nor a video the right column goes and the player grows into the middle. A
   * phone on its side (short and landscape) splits the same way: the middle on the left, the title
   * and transport on the right, since the portrait stack cannot fit in 393pt of height.
   *
   * A browsed song (not the one playing) behaves as it always has: the transport's play queues
   * the list it was opened from (`playFromList`), else the song's album, the scrubber is locked at 0, prev/next are off, lyrics don't track.
   */
  type Props = {
    album: AlbumSummary;
    song: ApiSong;
    trackIndex: number;
    /** The mode an `open()` asked for, if any (a row menu's "Song info" asks for `info`). */
    requestedMode?: RequestedDetailMode;
    /** Changes on every open(), so a repeat request for the song on screen still applies. */
    requestSeq?: number;
    /** Plays the list the song was opened from, from this song (see `DetailOpenOptions.play`). */
    playFromList?: () => void;
    video: SongVideo;
    onClose: () => void;
    onResetEnrichment?: () => void;
    /** Link to the standalone /track/[id] provenance timeline (Info's "View timeline"). */
    timelineHref?: string;
    /** "Add to playlist…": the host opens the sheet over this overlay. */
    onAddToPlaylist?: () => void;
    /** "Report wrong download…": the host opens the report sheet over this overlay. */
    onReport?: () => void;
    /** "Remove from library…": the host asks over this overlay. */
    onRemove?: () => void;
    /** Out: Video mode is up, so the host blurs the backdrop's copy of the clip behind it. */
    watching?: boolean;
  };
  let {
    album,
    song,
    trackIndex,
    requestedMode,
    requestSeq = 0,
    playFromList,
    video,
    onClose,
    onResetEnrichment,
    timelineHref,
    onAddToPlaylist,
    onReport,
    onRemove,
    watching = $bindable(false)
  }: Props = $props();

  // Fingerprint + Enrichment, the AI actions, sharing and video management are owner vocabulary
  // hitting owner-only endpoints. isAdmin is false for Demo too — it sees the member panel here.
  const isOwner = $derived(isAdmin(page.data.user));
  const fixes = $derived(songFixes(page.data.user, song));
  // The two-column layout is genuinely wider work (lyrics beside the art), so it waits for lg;
  // md–lg keeps the phone layout, centred.
  const wide = new MediaQuery('(min-width: 1024px)');

  // ── Lyrics state ────────────────────────────────────────────────────────────
  // The AI subsystem (transcribe/re-sync + pronunciation/translation, the LRCLIB-vs-AI default,
  // which document the viewer shows) lives in ai-lyrics.svelte.ts so its rules are unit-tested;
  // the experimental features are only offered when the provider is configured server-side.
  $effect(() => {
    void featuresStore.ensureLoaded();
  });
  const ai = createAiLyrics({
    song: () => song,
    isOwner: () => isOwner,
    lyricsFeatureEnabled: () => featuresStore.lyricsTranscription,
    translationFeatureEnabled: () => featuresStore.lyricsTranslation
  });
  // Load any existing AI documents when the song changes; the module guards re-entry itself.
  $effect(() => {
    ai.syncToSong();
  });

  // The stored LRCLIB lyrics and the AI transcription as documents (see now-playing-docs).
  const { lrclibDoc, aiDoc } = createNowPlayingLyricsDocs({ song: () => song, ai });
  $effect(() => lrclibDoc.syncToSong());
  $effect(() => aiDoc.syncToSong());
  const viewerDoc = $derived(ai.showAiInViewer ? aiDoc : lrclibDoc);

  // ── Mode ────────────────────────────────────────────────────────────────────
  type DetailMode = RequestedDetailMode | 'lyrics-video' | 'artwork';
  let mode = $state<DetailMode>('player');

  const online = $derived(offlineStore.canMutate);
  const lyrics = $derived(
    lyricsAvailability({
      hasLyrics: viewerDoc.hasAny,
      busy: online && ai.enhanceBusy,
      instrumental: ai.confirmedInstrumental,
      canRecheck: online && isOwner,
      canEnhance: online && ai.canEnhance
    })
  );
  const videoState = $derived(
    videoAvailability({
      playable: video.playable,
      settled: video.settled && video.songId === song.id,
      canManage: online && isOwner && offersMusicSources()
    })
  );
  // The reason a toggle is disabled, for its tooltip and accessible name.
  const lyricsWhy = $derived(
    !online ? 'unavailable offline' : ai.isInstrumental ? 'instrumental' : 'none for this song'
  );
  // The panel mounts on each open, so it starts on the artwork. A request that names a mode (a row
  // menu's "Song info") switches to it. One that names none is the host following playback to the
  // next song: the view the listener picked stays, except Lyrics for a song that has none — decided
  // once that song's own lyrics answer lands (this effect re-runs on `ai.lyricsSettled` until then).
  let appliedSeq: number | null = null;
  let appliedSongId: number | null = null;
  $effect(() => {
    const seq = requestSeq;
    const id = song.id;
    if (appliedSeq === seq && appliedSongId === id) return;
    const freshRequest = appliedSeq !== seq;
    if (freshRequest && requestedMode) mode = requestedMode;
    else {
      const current = untrack(() => mode);
      if (current === 'lyrics' || current === 'lyrics-video') {
        const next = lyricsOnNextSong({
          lyrics: untrack(() => lyrics),
          settled: ai.lyricsSettled
        });
        if (next === 'wait') return;
        if (next === 'leave') mode = current === 'lyrics' ? 'player' : 'video';
      }
    }
    appliedSeq = seq;
    appliedSongId = id;
  });

  // The Queue is the queue loaded on this device: offered while there is one, and left (back to the
  // artwork) when there no longer is — the music stopped, or the session went to another device.
  const queueAvailable = $derived(playerStore.queueEditable);
  $effect(() => {
    if (mode === 'queue' && !queueAvailable) mode = 'player';
  });

  let saveQueueOpen = $state(false);
  let saveQueueSelection = $state<QueuePlaylistSelection>({
    songIds: [],
    skippedCount: 0,
    truncatedCount: 0
  });
  const canSaveQueueAsPlaylist = $derived(
    online &&
      queueAvailable &&
      hasSaveableQueueSong(playerStore.currentSong, () => playerStore.upNext)
  );
  const saveQueueDescription = $derived(formatSaveQueueDescription(saveQueueSelection));

  function openSaveQueueSheet() {
    if (!online || !queueAvailable) return;
    const selection = collectQueuePlaylistSongIds(playerStore.currentSong, playerStore.upNext);
    if (selection.songIds.length === 0) return;
    saveQueueSelection = selection;
    saveQueueOpen = true;
  }

  async function saveQueueAsPlaylist(name: string) {
    const created = await playlistsStore.create(name, saveQueueSelection.songIds);
    const count = created.songIds.length;
    toast.success(`Saved “${created.name}”`, {
      description: `${count} ${count === 1 ? 'song' : 'songs'} from your queue`
    });
  }

  // Video mode needs a watchable clip; when it turns out there is none (or it disappears), fall
  // back rather than show an empty frame.
  $effect(() => {
    if (
      (mode === 'video' || mode === 'lyrics-video') &&
      video.settled &&
      video.songId === song.id &&
      !video.playable
    ) {
      mode = mode === 'lyrics-video' ? 'lyrics' : 'player';
    }
  });

  // The video's answer arrives after each song change; until it does, the last one stands, so
  // following playback through songs that all have one does not flash the lone player between them.
  let videoByDefault = $state(false);
  $effect(() => {
    if (video.settled) videoByDefault = video.playable;
  });

  // What the middle (compact) / right column (lg) shows. At lg the art is always on the left, so
  // "player" means the song's lyrics there, else its video. Info is only ever asked for: a song
  // with neither keeps the player alone, centred and larger (`playerOnly`).
  const content = $derived<DetailMode>(
    mode === 'artwork'
      ? 'player'
      : wide.current && mode === 'player'
        ? ai.hasLyrics
          ? 'lyrics'
          : videoByDefault
            ? 'video'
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

  // Behind the watch view the backdrop plays the same clip; sharp, it reads as the video twice.
  $effect(() => {
    watching = (content === 'video' || content === 'lyrics-video') && video.playable;
  });
  $effect(() => () => {
    watching = false;
  });

  // An explicit artwork choice bypasses the desktop's automatic lyrics/video default.
  function toggleMode(target: DetailMode) {
    if (target === 'lyrics' || target === 'video') {
      if (content === 'lyrics-video') mode = target === 'lyrics' ? 'video' : 'lyrics';
      else if (
        (target === 'lyrics' && content === 'video') ||
        (target === 'video' && content === 'lyrics')
      )
        mode = 'lyrics-video';
      else mode = content === target ? 'artwork' : target;
    } else mode = content === target ? 'player' : target;
  }

  function pressLyrics() {
    const press = mediaPress(lyrics, content === 'lyrics' || content === 'lyrics-video');
    if (press === 'toggle') toggleMode('lyrics');
    else if (press === 'offer') lyricsOfferOpen = true;
    else
      toast(
        !online
          ? 'Lyrics unavailable offline'
          : ai.isInstrumental
            ? 'This song is instrumental'
            : 'No lyrics for this song'
      );
  }

  function pressVideo() {
    const press = mediaPress(videoState, content === 'video' || content === 'lyrics-video');
    if (press === 'toggle') toggleMode('video');
    else if (press === 'offer') videoOfferOpen = true;
    else
      toast(
        !online
          ? 'Video unavailable offline'
          : video.settled && video.songId === song.id
            ? 'No music video for this song'
            : 'Still checking for a music video'
      );
  }

  async function recheckLyrics(): Promise<boolean> {
    const id = song.id;
    const outcome = await lrclibDoc.recheck();
    if (song.id !== id || outcome.status === 'skipped') return true;
    if (outcome.status === 'error') {
      toast.error(
        outcome.message,
        outcome.retryable ? { description: 'Try again in a moment.' } : undefined
      );
      return false;
    }
    if (outcome.status === 'updated' || lrclibDoc.hasAny) {
      toggleMode('lyrics');
      return true;
    }
    toast('Still no lyrics found for this track');
    return true;
  }

  async function findVideo(): Promise<boolean> {
    const id = song.id;
    const ok = await video.fetch();
    if (song.id !== id) return true;
    if (!ok) {
      toast.error('Could not start the video search', {
        description: 'Try again in a moment.'
      });
      return false;
    }
    toast('Looking for a video — it shows up when it’s ready');
    return true;
  }

  function showLyrics() {
    if (content !== 'lyrics') mode = 'lyrics';
  }

  // Compare: a split in the lg column; a nested sheet on a phone — mounted here, outside the mode
  // content, so it opens from the artwork or Info as well as from Lyrics.
  let compareOpen = $state(false);
  function openCompare() {
    if (wide.current) {
      if (!ai.comparing) ai.toggleCompare();
      showLyrics();
    } else {
      compareOpen = true;
    }
  }

  // "Improve with AI…" starts a paid AI job, so it asks first, with the explanation the desktop
  // control bar used to carry for this particular track.
  let aiConfirmOpen = $state(false);
  const aiHint = $derived(
    ai.canTranscribe && ai.canTranslate
      ? ai.hasLyrics
        ? 'Re-sync these lyrics to the audio and add a pronunciation guide + translation — one go.'
        : 'Transcribe the audio and add a pronunciation guide + translation — one go.'
      : ai.canTranscribe
        ? 'Transcribe the audio with AI to compare against the existing lyrics.'
        : 'Generate a pronunciation guide + English translation to sing along.'
  );
  function startEnhance() {
    showLyrics();
    void ai.enhance();
  }

  // Sheets about one song must not carry over to the next (follow-playback re-targets the panel
  // while it is open).
  $effect(() => {
    void song.id;
    untrack(() => {
      compareOpen = false;
      aiConfirmOpen = false;
      lyricsOfferOpen = false;
      videoOfferOpen = false;
    });
  });
  $effect(() => {
    // The split only exists at lg; don't leave it latched on (it suppresses the stacked
    // translation) after the window narrows.
    if (!wide.current && ai.showCompare) ai.toggleCompare();
  });

  let manageVideoOpen = $state(false);
  let lyricsOfferOpen = $state(false);
  let videoOfferOpen = $state(false);

  const lyricsOfferDescription = $derived(
    lrclibDoc.status === 'NotFound'
      ? 'No lyrics found for this track.'
      : lrclibDoc.status === 'Failed'
        ? 'Couldn’t load lyrics last time.'
        : 'Lyrics are added automatically once the track is matched.'
  );
  const lyricsOfferActions = $derived([
    { label: 'Search for lyrics again', onAction: recheckLyrics },
    // Picking it here is the confirmation: a second sheet would ask the same question again.
    ...(ai.canEnhance ? [{ label: ai.enhanceLabel, onAction: startEnhance }] : [])
  ]);
  const videoOfferTitle = $derived(
    videoProblem(video.info, video.infoUnavailable)?.text ?? 'No music video for this song'
  );
  const videoOfferActions = $derived([
    ...(video.info?.status === 'Fetching'
      ? []
      : [{ label: 'Find one automatically', onAction: findVideo }]),
    { label: 'Choose a video…', onAction: () => (manageVideoOpen = true) }
  ]);

  // ── Song facts ──────────────────────────────────────────────────────────────
  const isCurrentlyLoaded = $derived(playerStore.currentSong?.id === song.id);
  const playbackSource = $derived(isCurrentlyLoaded ? playerStore.playbackSource : null);
  const isCurrentlyPlaying = $derived(isCurrentlyLoaded && playerStore.isPlaying);
  // The account's session, when it plays on another device (or is only remembered): the transport
  // steers it there, a line under the toggle row says where, and this device's volume — which is
  // not what anyone is hearing — steps out of the way. The Devices button shows whenever the
  // feature is on (signed in, not the demo), with or without another device open — the rule on
  // both clients; alone, its picker says where other devices come from. (The mini player is the
  // quiet one: nothing about devices there while the music is here and no other device is open.)
  const transferring = $derived(isCurrentlyLoaded && Boolean(playbackSync.transferringTo));
  const castActive = $derived(
    isCurrentlyLoaded && (playerStore.castConnected || playerStore.castConnecting)
  );
  const castDeviceLabel = $derived(playerStore.castDeviceName ?? 'Chromecast');
  const elsewhere = $derived(
    isCurrentlyLoaded && (playbackSync.showsSession || transferring || castActive)
  );
  const deviceLine = $derived(
    !isCurrentlyLoaded
      ? null
      : castActive
        ? playerStore.castConnecting
          ? `Connecting to ${castDeviceLabel}…`
          : `Casting to ${castDeviceLabel}`
        : (playbackSync.transferringLine ?? playbackSync.line)
  );
  const showDevices = $derived(
    playbackSync.enabled || playerStore.castAvailable || playerStore.castConnected
  );
  // The art rests at full size for a browsed song (nothing is paused — it just isn't playing).
  const artPlaying = $derived(!isCurrentlyLoaded || playerStore.isPlaying);

  const trackTitle = $derived((song.title ?? song.fileName).trim() || song.fileName);
  const trackArtist = $derived((song.artist ?? album.artist).trim() || album.artist);
  // Deep-links into the Library, filtered to this track's artist / album. Match the grouping keys
  // the Library views use (artist = albumArtist ?? artist, album = the canonical AlbumSummary key)
  // so the target page is populated.
  const artistHref = $derived(`/library?artist=${encodeURIComponent(artistLabelForSong(song))}`);
  const albumHref = $derived(`/library?album=${encodeURIComponent(album.key)}`);
  const coverUrl = $derived(coverUrlForSong(song) ?? album.coverUrl ?? null);
  const lrclibUrl = $derived(
    lyricsSourceUrl(lrclibDoc.origin, lrclibDoc.geniusSongId, trackArtist, trackTitle)
  );

  // Quality, three ways: the capsule between the times ("FLAC", "MP3 320" — lossless formats
  // don't need a bitrate), the Info row, and the lg meta line.
  const LOSSLESS = new Set(['FLAC', 'ALAC', 'WAV', 'AIFF', 'AIF', 'APE', 'WV']);
  const ext = $derived((song.extension ?? '').replace(/^\./, '').toUpperCase());
  const formatCapsule = $derived(
    ext ? (LOSSLESS.has(ext) || !song.bitRate ? ext : `${ext} ${song.bitRate}`) : null
  );
  const formatLabel = $derived(
    ext ? (song.bitRate && song.bitRate > 0 ? `${ext} ${song.bitRate} kbps` : ext) : '—'
  );
  // Past 1.2× Dynamic Type the title may take a second line: a one-line title at that size cut
  // "Satellites Over Lisbon" to "Satellites Ove…", and the HIG asks to truncate less as text grows.
  let largeType = $state(dynamicTypeScale() > 1.2);
  $effect(() => {
    const onChange = () => (largeType = dynamicTypeScale() > 1.2);
    window.addEventListener(DYNAMIC_TYPE_CHANGE, onChange);
    return () => window.removeEventListener(DYNAMIC_TYPE_CHANGE, onChange);
  });

  const metaLine = $derived(
    [
      ext ? (song.bitRate ? `${ext} ${song.bitRate}` : ext) : null,
      formatDuration(song.durationSeconds),
      formatFileSize(song.fileSizeBytes),
      song.hasSyncedLyrics ? 'Synced lyrics' : null
    ]
      .filter((part) => part && part !== '—')
      .join(' · ')
  );

  const isLiked = $derived(Boolean(songsStore.likedAtOf(song)));
  const rating = $derived(songsStore.ratingOf(song));
  function handlePlayToggle() {
    if (isCurrentlyLoaded) {
      playerStore.togglePlay();
      return;
    }
    if (playFromList) {
      playFromList();
      return;
    }
    const queue = album.songs.map((s) => toPlayerSong(s, album.artist));
    void playerStore.playSong(toPlayerSong(song, album.artist), queue, trackIndex, {
      label: album.title,
      href: albumHref,
      shuffleScope: shuffleScopes.album(mergedAlbumKey())
    });
  }

  /**
   * The album page's key for this song: `album` is its folder's own card, and a merged album's page
   * (whose Shuffle this must share) is keyed by its first folder.
   */
  function mergedAlbumKey(): string {
    return songsStore.albums.find((a) => a.songs.some((s) => s.id === song.id))?.key ?? album.key;
  }

  function go(href: string) {
    onClose();
    void goto(href);
  }

  function hidePlayer() {
    playerStore.dismissMiniPlayer();
    onClose();
  }

  const videoLine = $derived.by(() => {
    const problem = videoProblem(video.info, video.infoUnavailable);
    if (problem) return problem;
    if (isOwner && video.playable)
      return { text: videoSyncLabel(video.info), tone: 'muted' as const };
    return null;
  });

  const queuePreview = $derived.by(() => {
    const enabled = isCurrentlyLoaded && queueAvailable;
    const previewLimit = wide.current ? 5 : 3;
    return buildQueuePreview({
      enabled,
      wide: wide.current,
      upNext: enabled ? playerStore.upNextSlice(previewLimit) : [],
      repeatLoop: enabled ? playerStore.repeatLoopSlice(previewLimit) : [],
      durationOf: (id) => songsStore.songsById.get(id)?.durationSeconds,
      onSelect: (index) => playerStore.skipToInQueue(index),
      onSelectRepeatLoop: (index) => playerStore.skipToRepeatLoop(index)
    });
  });
</script>

<!-- `relative z-10` on the top bar's controls: the grabber's 44pt hit strip reaches down into the
     bar, and must only take the taps that land where nothing else is. -->
{#snippet heart(size: 'lg' | 'md')}
  <FavouriteButton
    liked={isLiked}
    disabled={!online}
    title={online ? undefined : 'Requires connection'}
    aria-label={online ? undefined : 'Favourite — Requires connection'}
    onclick={() => void toggleLikeWithToast(song.id)}
    class="focus-visible:ring-ring relative z-10 size-11 shrink-0 rounded-full hover:bg-transparent focus-visible:ring-2 active:scale-90"
    iconClass={cn(
      size === 'lg' ? 'size-6' : 'size-5',
      isLiked ? 'text-[var(--np-liked,var(--primary))]' : 'text-foreground'
    )}
  />
{/snippet}

{#snippet moreMenu()}
  <NowPlayingMoreMenu
    {song}
    album={{ title: album.title, artist: album.artist }}
    {isOwner}
    isCurrent={isCurrentlyLoaded}
    isLyricsVisible={content === 'lyrics'}
    {ai}
    {viewerDoc}
    {lrclibDoc}
    {video}
    {lrclibUrl}
    {albumHref}
    {artistHref}
    onGo={go}
    onShowLyrics={showLyrics}
    onCompare={openCompare}
    onEnhance={() => (aiConfirmOpen = true)}
    onManageVideo={() => (manageVideoOpen = true)}
    onAddToPlaylist={() => onAddToPlaylist?.()}
    onSaveQueueAsPlaylist={canSaveQueueAsPlaylist ? openSaveQueueSheet : undefined}
    onReport={fixes.report ? onReport : undefined}
    onRemove={fixes.remove ? onRemove : undefined}
    onHidePlayer={hidePlayer}
    class="focus-visible:ring-ring relative z-10 focus-visible:ring-2"
  />
{/snippet}

<!-- Title (one line), the heart, "Artist — Album" as two links, then the Shared-by badge.
     The links are one line of body text (a 20px inline box); an after: strip grows each to 44pt
     without moving anything, and the line's own padding (cancelled by a negative margin) keeps the
     strips inside its truncation clip. -->
{#snippet titleBlock(withHeart = true)}
  <div class="flex min-w-0 items-center gap-2">
    <div class="min-w-0 flex-1">
      <h2 class={cn('text-title-2', largeType ? 'line-clamp-2' : 'truncate')} title={trackTitle}>
        {trackTitle}
      </h2>
      <p class="text-body text-muted-foreground -my-3 truncate py-3">
        <a
          href={artistHref}
          onclick={onClose}
          class="focus-visible:ring-ring pointer-fine:hover:text-foreground relative rounded-sm after:absolute after:inset-x-0 after:-inset-y-3 focus-visible:ring-2 focus-visible:outline-hidden pointer-fine:hover:underline"
        >
          {trackArtist}
        </a>
        <span aria-hidden="true"> — </span>
        <a
          href={albumHref}
          onclick={onClose}
          class="focus-visible:ring-ring pointer-fine:hover:text-foreground relative rounded-sm after:absolute after:inset-x-0 after:-inset-y-3 focus-visible:ring-2 focus-visible:outline-hidden pointer-fine:hover:underline"
        >
          {album.title}
        </a>
      </p>
    </div>
    {#if withHeart}{@render heart('lg')}{/if}
  </div>
  {#if !online}
    <p class="text-caption-1 text-muted-foreground mt-1 flex items-center gap-1.5">
      <Heart class="size-3.5 shrink-0" aria-hidden="true" />
      <span>Favourites require a connection</span>
    </p>
  {/if}
  {#if song.sharedByUserId}
    <div class="mt-2 flex flex-wrap items-center gap-2">
      <SharedByBadge {song} />
    </div>
  {/if}
{/snippet}

<!-- Lyrics · AirPlay (only where Safari reports a receiver) · Devices (signed in, not the demo) ·
     Video (always shown; it says why when there is none) · Info · Queue (while a queue is loaded here). While the music plays on
     another device, the line under the row says where, and opens the same picker. -->
{#snippet bottomRow()}
  <div class="flex items-center justify-evenly" data-mh-rocker>
    <NowPlayingModeButton
      label="Lyrics"
      icon={MessageSquareQuote}
      active={content === 'lyrics' || content === 'lyrics-video'}
      mediaToggle
      wide={wide.current}
      availability={lyrics}
      why={lyricsWhy}
      onclick={pressLyrics}
    />
    <AirPlayButton visible={isCurrentlyLoaded} />
    {#if showDevices}
      <DevicePicker nested>
        {#snippet trigger(props)}
          <button
            {...props}
            type="button"
            class={cn(
              'focus-visible:ring-ring flex size-11 items-center justify-center rounded-full transition-colors focus-visible:ring-2 focus-visible:outline-hidden',
              elsewhere
                ? 'text-primary'
                : 'text-muted-foreground pointer-fine:hover:text-foreground'
            )}
            aria-label={deviceLine ? `Devices. ${deviceLine}` : 'Devices'}
            aria-busy={transferring ? 'true' : undefined}
            title={deviceLine ?? 'Devices'}
          >
            <!-- Lit like a selected mode while the music is on another device or transferring. -->
            <span
              class={cn(
                'flex h-8 w-11 items-center justify-center rounded-full transition-colors duration-200',
                elsewhere && 'bg-[var(--np-fill)]'
              )}
            >
              {#if transferring}
                <Loader2
                  class="size-[22px] animate-spin motion-reduce:animate-none"
                  aria-hidden="true"
                />
              {:else}
                <MonitorSpeaker class="size-[22px]" />
              {/if}
            </span>
          </button>
        {/snippet}
      </DevicePicker>
    {/if}
    <NowPlayingModeButton
      label="Video"
      icon={MonitorPlay}
      active={content === 'video' || content === 'lyrics-video'}
      mediaToggle
      wide={wide.current}
      availability={videoState}
      why={online ? 'none for this song' : 'unavailable offline'}
      onclick={pressVideo}
    />
    <NowPlayingModeButton
      label="Info"
      icon={Info}
      active={content === 'info'}
      wide={wide.current}
      onclick={() => toggleMode('info')}
    />
    {#if queueAvailable}
      <NowPlayingModeButton
        label="Queue"
        icon={ListMusic}
        active={content === 'queue'}
        wide={wide.current}
        onclick={() => toggleMode('queue')}
      />
    {/if}
  </div>
  {#if deviceLine}
    {@const DeviceIcon =
      DEVICE_ICONS[transferring ? playbackSync.transferringKind : playbackSync.activeKind]}
    <DevicePicker nested>
      {#snippet trigger(props)}
        <!-- 32pt tall (above the 28pt floor) so the footer does not grow by a full 44. -->
        <button
          {...props}
          type="button"
          class={cn(
            'text-footnote focus-visible:ring-ring mx-auto flex h-8 max-w-full items-center gap-1.5 rounded-full px-3 focus-visible:ring-2 focus-visible:outline-hidden',
            castActive || transferring || playbackSync.isRemote
              ? 'text-primary'
              : 'text-muted-foreground'
          )}
          aria-label={`${deviceLine}. Choose a device`}
          aria-busy={transferring ? 'true' : undefined}
        >
          {#if transferring}
            <Loader2
              class="size-4 shrink-0 animate-spin motion-reduce:animate-none"
              aria-hidden="true"
            />
          {:else}
            <DeviceIcon class="size-4 shrink-0" />
          {/if}
          <span class="truncate">{deviceLine}</span>
        </button>
      {/snippet}
    </DevicePicker>
  {/if}
{/snippet}

<!-- At lg the meta line above the scrubber already reads "FLAC 1411 · 3:06 · …", so the format
     capsule would say it twice; only the speed capsule (when not 1×) stays under the bar there. -->
{#snippet transport(layout?: Snippet<[Snippet, Snippet, Snippet]>)}
  <SongTransport
    isActive={isCurrentlyLoaded}
    isPlaying={isCurrentlyPlaying}
    fallbackDuration={song.durationSeconds ?? 0}
    onPlayToggle={handlePlayToggle}
    format={wide.current ? null : formatCapsule}
    {layout}
    media
    shuffle
  />
{/snippet}

{#snippet consoleLike()}
  {@render heart('lg')}
  <small aria-hidden="true">Like</small>
{/snippet}

{#snippet condensedRight()}
  {@render heart('md')}
{/snippet}

{#snippet videoCaption()}
  <p
    class={cn(
      'text-footnote text-center',
      videoLine?.tone === 'destructive' ? 'text-destructive-text' : 'text-muted-foreground'
    )}
  >
    {videoLine?.text}
  </p>
{/snippet}

{#snippet tabLoading(label: string)}
  <SheetStatusNotice
    kind="loading"
    message={label}
    class="flex-1 py-0"
    spinnerClass="motion-reduce:animate-none"
  />
{/snippet}

{#snippet tabError(message: string, retry: () => void, info: LazyOverlayErrorInfo)}
  <LoadErrorState
    variant="empty"
    title={info.updateReady ? 'MusicHoarder was updated' : message}
    detail={info.updateReady ? 'Refresh to keep going.' : null}
    retryLabel={info.updateReady ? 'Refresh' : 'Retry'}
    onRetry={info.updateReady ? info.reload : retry}
    class="flex-1 justify-center py-8"
  />
{/snippet}

{#snippet videoLyrics()}
  <LazyOverlay
    active={content === 'lyrics-video'}
    load={() => import('#lib/components/file-browser/now-playing/VideoLyricsOverlay.svelte')}
    keepMounted={false}
  >
    {#snippet children(VideoLyricsOverlayView)}
      <VideoLyricsOverlayView
        doc={viewerDoc}
        currentTimeMs={isCurrentlyLoaded ? playerStore.currentTime * 1000 : null}
        secondarySynced={ai.secondarySynced}
        secondaryPlain={ai.secondaryPlain}
      />
    {/snippet}
  </LazyOverlay>
{/snippet}

{#snippet videoHousing(housing: VideoHousing)}
  {#await import('#lib/hardware/HardwareVideo.svelte') then { default: HardwareVideo }}
    <HardwareVideo {housing} status={videoLine} />
  {:catch}
    {@render housing.screen()}
    {#if videoLine}{@render videoCaption()}{/if}
  {/await}
{/snippet}

<!-- The swapping region: the compact middle, or the lg right column. Each secondary mode loads
     lazily on first activation; Info stays mounted (hidden) once loaded so its lazy fetches
     settle once per song however often the mode changes. -->
{#snippet modeContent()}
  {@const monitor = skinHousing(videoHousing)}
  {@const videoActive = (content === 'video' || content === 'lyrics-video') && video.playable}
  <LazyOverlay
    active={content === 'lyrics'}
    load={() => import('#lib/components/file-browser/now-playing/NowPlayingLyrics.svelte')}
    keepMounted={false}
    errorMessage={null}
  >
    {#snippet children(NowPlayingLyricsView)}
      <NowPlayingLyricsView
        {ai}
        {song}
        {lrclibDoc}
        {aiDoc}
        {isOwner}
        {isCurrentlyLoaded}
        wide={wide.current}
        {lrclibUrl}
      />
    {/snippet}
    {#snippet fallback()}
      {@render tabLoading('Loading lyrics…')}
    {/snippet}
    {#snippet error(retry, info)}
      {@render tabError('Couldn’t load lyrics.', retry, info)}
    {/snippet}
  </LazyOverlay>
  <LazyOverlay
    active={videoActive}
    load={() => import('#lib/components/file-browser/VideoWatchTab.svelte')}
    keepMounted={false}
    errorMessage={null}
  >
    {#snippet children(VideoWatchTabView)}
      <!-- The whole middle (the whole column at lg) is the clip's stage: the watch view fits the
           picture into it, with the status line right under the picture. -->
      <div class={cn('flex min-h-0 flex-1 flex-col', !wide.current && 'px-4 py-3')}>
        <VideoWatchTabView
          streamUrl={video.localStream}
          songId={song.id}
          offsetMs={video.offsetMs}
          generation={video.generation}
          title={trackTitle}
          artist={trackArtist}
          fallbackDuration={song.durationSeconds ?? 0}
          caption={videoLine ? videoCaption : undefined}
          housing={monitor}
          lyricsVisible={content === 'lyrics-video'}
          lyricsAvailability={lyrics}
          onToggleLyrics={pressLyrics}
          lyricsOverlay={videoLyrics}
          syncedLyrics={viewerDoc.synced}
          secondarySynced={ai.secondarySynced}
          onPlayRequest={handlePlayToggle}
        />
      </div>
    {/snippet}
    {#snippet fallback()}
      {@render tabLoading('Loading video…')}
    {/snippet}
    {#snippet error(retry, info)}
      {@render tabError('Couldn’t load video player.', retry, info)}
    {/snippet}
  </LazyOverlay>
  <LazyOverlay
    active={content === 'queue'}
    load={() => import('#lib/components/file-browser/now-playing/NowPlayingQueue.svelte')}
    keepMounted={false}
    errorMessage={null}
  >
    {#snippet children(NowPlayingQueueView)}
      <NowPlayingQueueView
        wide={wide.current}
        onSaveAsPlaylist={canSaveQueueAsPlaylist ? openSaveQueueSheet : undefined}
      />
    {/snippet}
    {#snippet fallback()}
      {@render tabLoading('Loading queue…')}
    {/snippet}
    {#snippet error(retry, info)}
      {@render tabError('Couldn’t load queue.', retry, info)}
    {/snippet}
  </LazyOverlay>
  <div class={cn('flex min-h-0 flex-1 flex-col', content !== 'info' && 'hidden')}>
    <LazyOverlay
      active={content === 'info'}
      load={() => import('#lib/components/file-browser/now-playing/NowPlayingInfo.svelte')}
      keepMounted={true}
      errorMessage={null}
    >
      {#snippet children(NowPlayingInfoView)}
        <NowPlayingInfoView
          {album}
          {song}
          {trackIndex}
          active={content === 'info'}
          {isOwner}
          {trackTitle}
          {trackArtist}
          {artistHref}
          {albumHref}
          lyricsStatus={ai.lyricsStatus}
          lyricsOrigin={lrclibDoc.origin}
          geniusSongId={lrclibDoc.geniusSongId}
          {formatLabel}
          onNavigate={onClose}
          {onResetEnrichment}
          {timelineHref}
        />
      {/snippet}
      {#snippet fallback()}
        {@render tabLoading('Loading song info…')}
      {/snippet}
      {#snippet error(retry, info)}
        {@render tabError('Couldn’t load song info.', retry, info)}
      {/snippet}
    </LazyOverlay>
  </div>
{/snippet}

{#snippet ratingControl()}
  <div class="mt-2 flex items-center gap-2">
    <StarRating
      value={rating}
      size="md"
      disabled={!online}
      label="Rate {trackTitle}"
      onchange={(next) => void setRatingWithToast(song.id, next)}
    />
  </div>
{/snippet}

{#snippet sourceLink()}
  <NowPlayingSourceLink source={playbackSource} onNavigate={onClose} />
{/snippet}

<NowPlayingLayout
  wide={wide.current}
  {stage}
  {trackTitle}
  {trackArtist}
  albumTitle={album.title}
  {coverUrl}
  {isCurrentlyLoaded}
  {isCurrentlyPlaying}
  {artPlaying}
  durationSeconds={song.durationSeconds}
  {metaLine}
  {elsewhere}
  showQueuePreview={isCurrentlyLoaded}
  {queuePreview}
  {onClose}
  onShowArtwork={() => (mode = 'player')}
  headerCenter={sourceLink}
  headerRight={moreMenu}
  {condensedRight}
  {titleBlock}
  {ratingControl}
  {consoleLike}
  {transport}
  {bottomRow}
  {modeContent}
/>

{#if !wide.current && ai.canCompare}
  <LazyOverlay
    active={!wide.current && ai.canCompare && compareOpen}
    load={() => import('#lib/components/file-browser/now-playing/LyricsCompareSheet.svelte')}
    keepMounted={true}
    onError={() => (compareOpen = false)}
  >
    {#snippet children(LyricsCompareSheetView)}
      <LyricsCompareSheetView
        bind:open={compareOpen}
        {ai}
        songId={song.id}
        {lrclibDoc}
        {aiDoc}
        {isCurrentlyLoaded}
        {lrclibUrl}
      />
    {/snippet}
  </LazyOverlay>
{/if}

{#if online && ai.canEnhance}
  <ActionSheet
    bind:open={aiConfirmOpen}
    title={`${ai.enhanceLabel}?`}
    description={aiHint}
    actions={[{ label: ai.enhanceLabel, onAction: startEnhance }]}
  />
{/if}

{#if online}
  <PlaylistNameSheet
    bind:open={saveQueueOpen}
    nested
    title="Save queue as playlist"
    description={saveQueueDescription}
    actionLabel="Save"
    onsubmit={saveQueueAsPlaylist}
  />
{/if}

{#if online && isOwner}
  <ActionSheet
    bind:open={lyricsOfferOpen}
    title="No lyrics for this song"
    description={lyricsOfferDescription}
    actions={lyricsOfferActions}
  />
  <ActionSheet bind:open={videoOfferOpen} title={videoOfferTitle} actions={videoOfferActions} />
  <LazyOverlay
    active={online && isOwner && manageVideoOpen}
    load={() => import('#lib/components/file-browser/now-playing/ManageVideoSheet.svelte')}
    keepMounted={true}
    onError={() => (manageVideoOpen = false)}
  >
    {#snippet children(ManageVideoSheetView)}
      <ManageVideoSheetView
        bind:open={manageVideoOpen}
        {video}
        title={`${trackTitle} — ${trackArtist}`}
      />
    {/snippet}
  </LazyOverlay>
{/if}

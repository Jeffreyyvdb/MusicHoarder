<script lang="ts">
  import { toggleLikeWithToast } from '#lib/library/toggle-like.ts';
  import { setRatingWithToast } from '#lib/library/set-rating.ts';
  import {
    Cast,
    Disc3,
    EyeOff,
    Heart,
    HeartOff,
    Loader2,
    Maximize2,
    Mic2,
    MonitorSpeaker,
    Moon,
    Pause,
    Play,
    Quote,
    Rewind,
    RotateCw,
    FastForward,
    Volume2,
    VolumeX,
    X
  } from '@lucide/svelte';
  import { tick } from 'svelte';
  import { EASE_OUT, fly, prefersReducedMotion } from '#lib/motion.ts';
  import { trackSlideIn, trackSlideOut } from '#lib/track-slide.ts';
  import { cubicOut } from 'svelte/easing';
  import { goto } from '$app/navigation';
  import { playerStore } from '#lib/stores/player.svelte.ts';
  import { bareTrigger, glassSurface } from '#lib/glass/glass.svelte.ts';
  import { glassSeek, glassSlider } from '#lib/glass/glass-controls.svelte.ts';
  import { barGlass } from '#lib/glass/surfaces.ts';
  import { playbackSync } from '#lib/stores/playback-sync.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { songsStore } from '#lib/stores/songs.svelte.ts';
  import DevicePicker from '#lib/components/playback-sync/DevicePicker.svelte';
  import { DEVICE_ICONS } from '#lib/components/playback-sync/device-icons.ts';
  import { seekTargetForKey } from '#lib/player-seek.ts';
  import { loadSongDetail, prefetchOnIntent } from '#lib/lazy-views.ts';
  import { songDetail } from '#lib/stores/song-detail.svelte.ts';
  import { playerSwipe } from '#lib/actions/player-swipe.ts';
  import { longpress, type LongPressPoint } from '#lib/actions/long-press.ts';
  import { IsMobile } from '#lib/hooks/is-mobile.svelte.ts';
  import { FavouriteButton } from '#lib/components/ui/favourite-button/index.ts';
  import { StarRating } from '#lib/components/ui/star-rating/index.ts';
  import { albumKeyForSong } from '#lib/api-client.ts';
  import { page } from '$app/state';
  import { canRequestMusic } from '#lib/auth/capabilities.ts';
  import { catalogAdds } from '#lib/catalog-adds.svelte.ts';
  import { isCatalogLiked, toggleCatalogLike } from '#lib/catalog-library.ts';
  import { isCatalogSong } from '#lib/catalog-song.ts';
  import { artistOf } from '#lib/track-list-view.svelte.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import { MoreActionsButton } from '#lib/components/ui/more-actions-button/index.ts';
  import Cover from '#lib/components/file-browser/Cover.svelte';
  import SongTransportSleepTimerPill from '#lib/components/file-browser/SongTransportSleepTimerPill.svelte';
  import SleepTimerSubmenu from '#lib/components/file-browser/now-playing/SleepTimerSubmenu.svelte';
  import { formatSleepTimerStatus } from '#lib/components/file-browser/now-playing/sleep-timer.ts';
  import PlaybackEqualizer from '#lib/components/PlaybackEqualizer.svelte';
  import PlaybackSpinner from '#lib/components/PlaybackSpinner.svelte';
  import { formatDuration, formatElapsed } from '#lib/formatters.ts';
  import {
    isPlaybackBusy,
    playbackStatusLabel,
    transportPlayAriaLabel
  } from '#lib/playback-status.ts';
  import {
    blurAfterPointerClick,
    cn,
    mediaFocusRingClass,
    transportGlyphClass
  } from '#lib/utils.ts';
  import { captureFocusHandoff } from '#lib/focus-handoff.ts';

  // Two layouts. Compact (below md): an iOS mini player — a glass capsule docked above the tab bar
  // (or whatever owns the bottom slot), art · title/artist · play · next, the whole bar opening
  // Now Playing on a tap or a swipe up, and everything else behind a long-press. md+: the macOS
  // Music bar, centred, with the seek line, like, lyrics, volume and hide.
  // The compact bar positions from the geometry vars in app.css, like the tab bar and the content
  // padding; the md+ bar sits 12px off the bottom, which app.css's md+ 88px clearance allows for.
  const isMobile = new IsMobile();

  function miniExit() {
    return { y: 8, duration: 200, easing: cubicOut };
  }

  // Progress as a 0..1 fraction. Driven into the seek bar via `transform: scaleX`
  // (composite-only) rather than a bits-ui Slider, whose per-value reflow on the
  // ~10 Hz time tick saturates the main thread and starves audio playback.
  const progress = $derived(
    playerStore.duration > 0
      ? Math.max(0, Math.min(1, playerStore.currentTime / playerStore.duration))
      : 0
  );

  const canSeek = $derived(Number.isFinite(playerStore.duration) && playerStore.duration > 0);
  const playbackStatus = $derived(playerStore.playbackStatus);
  const isBusy = $derived(isPlaybackBusy(playbackStatus));
  const statusLabel = $derived(playbackStatusLabel(playbackStatus));
  const sleepTimerStatus = $derived(
    playerStore.sleepTimerAvailable
      ? formatSleepTimerStatus(playerStore.sleepTimerMode, playerStore.sleepTimerRemainingSeconds)
      : null
  );
  const restorePillLabel = $derived.by(() => {
    const song = playerStore.currentSong;
    return song ? `Show player, ${song.title} by ${song.artist}` : 'Show player';
  });

  // Apple-Music-style subtitle: "Artist — Album" when the album is known, artist
  // alone otherwise (em dash, matching the macOS now-playing bar).
  const subtitle = $derived.by(() => {
    const song = playerStore.currentSong;
    if (!song) return '';
    const album = song.album?.trim();
    return album ? `${song.artist} — ${album}` : song.artist;
  });

  // Liked state comes from the library row (PlayerSong doesn't carry it); the
  // lookup misses for non-library playback (e.g. share links), hiding the heart.
  const librarySong = $derived.by(() => {
    const id = playerStore.currentSong?.id;
    return id == null ? undefined : songsStore.songsById.get(id);
  });
  const catalogId = $derived.by(() => {
    const song = playerStore.currentSong;
    return song && isCatalogSong(song) ? song.catalogId : null;
  });
  $effect(() => {
    if (catalogId) catalogAdds.know(catalogId);
  });
  const catalogTrack = $derived(catalogId ? catalogAdds.track(catalogId) : undefined);
  // A song from the catalog has a heart only for someone who may save it: liking it does.
  const canLike = $derived(catalogId === null || canRequestMusic(page.data.user));
  const isLiked = $derived.by(() => {
    if (librarySong) return Boolean(songsStore.likedAtOf(librarySong));
    return catalogTrack ? isCatalogLiked(catalogTrack) : false;
  });
  const rating = $derived(librarySong ? songsStore.ratingOf(librarySong) : null);
  const online = $derived(offlineStore.canMutate);
  const streamsFromCatalog = $derived(
    playerStore.currentSong !== null && isCatalogSong(playerStore.currentSong)
  );

  async function toggleLike() {
    if (librarySong) await toggleLikeWithToast(librarySong.id);
    else if (catalogTrack) await toggleCatalogLike(catalogTrack);
  }

  async function updateRating(next: number | null) {
    if (librarySong) await setRatingWithToast(librarySong.id, next);
  }

  const prefetchNowPlaying = prefetchOnIntent(loadSongDetail);

  function openNowPlaying() {
    const id = playerStore.currentSong?.id;
    if (id != null) songDetail.open(id);
  }

  function openLyrics() {
    const id = playerStore.currentSong?.id;
    if (id != null) songDetail.open(id, undefined, { mode: 'lyrics' });
  }

  // The account's session, when the bar shows it playing on another device ("Playing on iPhone")
  // or remembered from one ("Last played on iPhone"). The line is its own target and opens the
  // device picker; tinted only while the music is live somewhere. With the music here and no
  // other device open, nothing about devices shows at all.
  const transferring = $derived(Boolean(playbackSync.transferringTo));
  const castConnected = $derived(playerStore.castConnected);
  const castConnecting = $derived(playerStore.castConnecting);
  const castActive = $derived(castConnected || castConnecting);
  const castDeviceLabel = $derived(playerStore.castDeviceName ?? 'Chromecast');
  const deviceLine = $derived(
    castActive
      ? castConnecting
        ? `Connecting to ${castDeviceLabel}…`
        : `Casting to ${castDeviceLabel}`
      : (playbackSync.transferringLine ?? playbackSync.line)
  );
  const devicePlace = $derived(
    castActive ? castDeviceLabel : (playbackSync.transferringPlace ?? playbackSync.place)
  );
  const DeviceIcon = $derived(
    castActive
      ? Cast
      : DEVICE_ICONS[transferring ? playbackSync.transferringKind : playbackSync.activeKind]
  );
  const deviceTone = $derived(
    castActive || transferring || playbackSync.isRemote ? 'text-primary' : 'text-muted-foreground'
  );
  const showOutputPicker = $derived(
    playbackSync.hasOtherDevices ||
      playerStore.castAvailable ||
      playerStore.airPlayAvailable ||
      castActive
  );

  $effect(() => {
    playerStore.initCast();
  });

  // ── compact: long-press menu ──────────────────────────────────────────────
  // iOS never sends `contextmenu` for a touch-and-hold, so the menu opens from the longpress action
  // (and from a right-click, for a narrow desktop window). It anchors at the finger via an
  // invisible trigger placed at that point. Its visible twins are the heart and the ⋯ menu in Now
  // Playing, where "Hide player" also lives.
  let menuOpen = $state(false);
  let menuPoint = $state({ x: 0, y: 0 });
  let barEl: HTMLDivElement | null = $state(null);
  let wideBarEl: HTMLDivElement | null = $state(null);
  let compactRestoreEl: HTMLButtonElement | null = $state(null);
  let wideRestoreEl: HTMLDivElement | null = $state(null);
  let menuContentEl: HTMLDivElement | null = $state(null);
  let menuReturnTarget: HTMLElement | null = null;
  let dismissingFromMenu = false;

  let trackEl: HTMLButtonElement | null = $state(null);

  const RUBBER_BAND = 0.2;

  function dragTrack(dx: number) {
    if (!trackEl) return;
    const x = dx < 0 && !playerStore.hasNext ? dx * RUBBER_BAND : dx;
    trackEl.style.transition = 'none';
    trackEl.style.transform = `translate3d(${x}px, 0, 0)`;
  }

  function settleTrack() {
    const el = trackEl;
    if (!el || !el.style.transform) return;
    const resting = Math.abs(new DOMMatrixReadOnly(getComputedStyle(el).transform).m41) < 0.5;
    const clear = () => {
      el.style.transition = '';
      el.style.transform = '';
    };
    if (resting || prefersReducedMotion()) return clear();
    el.style.transition = `transform 200ms ${EASE_OUT}`;
    el.style.transform = 'translate3d(0, 0, 0)';
    el.addEventListener('transitionend', clear, { once: true });
  }

  async function skipThenRecentre(go: () => void) {
    const id = playerStore.currentSong?.id;
    go();
    await tick();
    if (playerStore.currentSong?.id === id) settleTrack();
  }

  // At the finger's x but on the capsule's top edge, so the menu rises above the whole bar (as an
  // iOS context menu clears the thing it was opened on) instead of covering its titles.
  function openMenuAt(point: LongPressPoint, returnTarget: HTMLElement | null = null) {
    const rect = barEl?.getBoundingClientRect();
    menuPoint = { x: rect ? point.x - rect.left : 0, y: 0 };
    menuReturnTarget = returnTarget;
    dismissingFromMenu = false;
    menuOpen = true;
  }

  function restoreCompactMiniPlayer(e: MouseEvent) {
    blurAfterPointerClick(e);
    const handoff = captureFocusHandoff(compactRestoreEl);
    playerStore.restoreMiniPlayer();
    void handoff.moveAfterTick([
      () => barEl?.querySelector<HTMLElement>('[data-mh-np-opener]:not([tabindex="-1"])'),
      () => barEl?.querySelector<HTMLElement>('button:not([tabindex="-1"])')
    ]);
  }

  function restoreDesktopMiniPlayer(e: MouseEvent) {
    blurAfterPointerClick(e);
    const handoff = captureFocusHandoff(wideRestoreEl);
    playerStore.restoreMiniPlayer();
    void handoff.moveAfterTick([
      () => wideBarEl?.querySelector<HTMLElement>('button[aria-label="Hide player"]'),
      () => wideBarEl?.querySelector<HTMLElement>('[data-mh-np-opener]:not([tabindex="-1"])')
    ]);
  }

  function dismissCompactMiniPlayer() {
    dismissingFromMenu = true;
    const handoff = captureFocusHandoff([barEl, menuContentEl]);
    playerStore.dismissMiniPlayer();
    void handoff.moveAfterTick([
      () => document.querySelector<HTMLElement>('[data-mh-mini-restore="compact"]')
    ]);
  }

  function dismissDesktopMiniPlayer(e: MouseEvent) {
    blurAfterPointerClick(e);
    const handoff = captureFocusHandoff(wideBarEl);
    playerStore.dismissMiniPlayer();
    void handoff.moveAfterTick([
      () => document.querySelector<HTMLElement>('[data-mh-mini-restore-trigger]')
    ]);
  }

  function openMenuFromButton(e: MouseEvent) {
    const button = e.currentTarget as HTMLElement;
    const rect = button.getBoundingClientRect();
    openMenuAt({ x: rect.left + rect.width / 2, y: rect.top }, button);
  }

  function onContextMenu(e: MouseEvent) {
    e.preventDefault();
    const target =
      (document.activeElement instanceof HTMLElement && barEl?.contains(document.activeElement)
        ? document.activeElement
        : null) ??
      barEl?.querySelector<HTMLElement>('[data-mh-np-opener]') ??
      null;
    // The keyboard's Menu key (or Shift+F10) sends a contextmenu with no pointer position: open it
    // above the focused control (or capsule) instead of at the corner of the window.
    if (e.clientX === 0 && e.clientY === 0) {
      const rect = (target ?? barEl)?.getBoundingClientRect();
      openMenuAt({ x: rect ? rect.left + rect.width / 2 : 0, y: rect ? rect.top : 0 }, target);
      return;
    }
    openMenuAt({ x: e.clientX, y: e.clientY }, target);
  }

  let seekEl: HTMLDivElement | null = $state(null);
  // Drives the thumb + thickened track on a touch drag, which produces no `:hover` at all
  // (Tailwind gates `hover:` behind `@media (hover: hover)`).
  let seekDragging = $state(false);

  function seekToClientX(clientX: number) {
    if (!seekEl || !canSeek) return;
    const rect = seekEl.getBoundingClientRect();
    if (rect.width <= 0) return;
    const ratio = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
    playerStore.seek(ratio * playerStore.duration);
  }

  function onSeekPointerDown(e: PointerEvent) {
    // Capture unconditionally so a drag begun while metadata is still loading
    // keeps tracking and starts seeking the moment duration becomes known.
    (e.currentTarget as HTMLDivElement).setPointerCapture(e.pointerId);
    seekDragging = true;
    seekToClientX(e.clientX);
  }

  function onSeekPointerMove(e: PointerEvent) {
    const el = e.currentTarget as HTMLDivElement;
    if (!el.hasPointerCapture(e.pointerId)) return;
    seekToClientX(e.clientX);
  }

  function onSeekPointerUp() {
    seekDragging = false;
  }

  function onSeekKeyDown(e: KeyboardEvent) {
    if (!canSeek) return;
    const next = seekTargetForKey(e.key, playerStore.currentTime, playerStore.duration);
    if (next === null) return;
    e.preventDefault();
    playerStore.seek(next);
  }

  // Volume uses the same lightweight pointer-driven track as the seek bar (a
  // bits-ui Slider here looked inconsistent and shipped extra reflow), so they
  // share visual language and behaviour.
  let volumeEl: HTMLDivElement | null = $state(null);

  function setVolumeFromClientX(clientX: number) {
    if (!volumeEl) return;
    const rect = volumeEl.getBoundingClientRect();
    if (rect.width <= 0) return;
    const ratio = Math.max(0, Math.min(1, (clientX - rect.left) / rect.width));
    playerStore.setVolume(ratio);
  }

  function onVolumePointerDown(e: PointerEvent) {
    (e.currentTarget as HTMLDivElement).setPointerCapture(e.pointerId);
    setVolumeFromClientX(e.clientX);
  }

  function onVolumePointerMove(e: PointerEvent) {
    const el = e.currentTarget as HTMLDivElement;
    if (!el.hasPointerCapture(e.pointerId)) return;
    setVolumeFromClientX(e.clientX);
  }

  function onVolumeKeyDown(e: KeyboardEvent) {
    const v = playerStore.volume;
    let next: number | null = null;
    switch (e.key) {
      case 'ArrowLeft':
      case 'ArrowDown':
        next = v - 0.05;
        break;
      case 'ArrowRight':
      case 'ArrowUp':
        next = v + 0.05;
        break;
      case 'Home':
        next = 0;
        break;
      case 'End':
        next = 1;
        break;
    }
    if (next === null) return;
    e.preventDefault();
    playerStore.setVolume(Math.max(0, Math.min(1, next)));
  }
</script>

{#if playerStore.currentSong && !playerStore.isPanelMounted}
  {@const song = playerStore.currentSong}
  {#if playerStore.isMiniPlayerDismissed}
    {#if isMobile.current}
      <!-- Compact restore pill: frosted glass capsule docked above the trailing Search circle
           (--mh-player-bottom). Keeps a >=44x44px touch target and reserves compact clearance via
           data-mh-player="minimized" (--mh-player-space: 52px). -->
      <button
        bind:this={compactRestoreEl}
        type="button"
        data-mh-mini-restore="compact"
        aria-label={restorePillLabel}
        onclick={restoreCompactMiniPlayer}
        class="mh-mini-enter mh-glass mh-chrome focus-ring text-foreground fixed right-[max(16px,env(safe-area-inset-right))] bottom-(--mh-player-bottom) z-40 inline-flex min-h-11 min-w-11 items-center gap-2 rounded-full pr-3.5 pl-2.5 transition-transform active:scale-[0.98] motion-reduce:transition-none"
        out:fly={miniExit()}
        {@attach glassSurface(barGlass)}
      >
        <Cover
          artist={song.artist}
          title={song.title}
          coverUrl={song.coverUrl ?? null}
          size={24}
          corner={6}
          class="size-6 shrink-0"
        />
        {#if isBusy}
          <PlaybackSpinner class="text-primary size-3.5 shrink-0" />
        {:else if playbackStatus === 'playing'}
          <PlaybackEqualizer playing class="text-primary shrink-0" />
        {:else}
          <Pause
            class="text-muted-foreground size-3.5 shrink-0"
            fill="currentColor"
            strokeWidth={1.5}
            aria-hidden="true"
          />
        {/if}
        <span class="text-footnote font-medium whitespace-nowrap">Show player</span>
      </button>
    {:else}
      <!-- Desktop restore pill: bottom-right glass capsule with thumbnail, Show player trigger,
           and quick play/pause toggle. Reserves compact clearance via data-mh-player="minimized"
           (--mh-content-pad: 64px when the pipeline drawer is closed). -->
      <div
        bind:this={wideRestoreEl}
        role="group"
        aria-label="Minimized player"
        data-mh-mini-restore="wide"
        class="mh-mini-enter mh-glass mh-chrome fixed right-4 bottom-3 z-40 flex h-11 items-center gap-1 rounded-full p-1 pr-1.5 select-none"
        out:fly={miniExit()}
        {@attach glassSurface(barGlass)}
      >
        <button
          type="button"
          data-mh-mini-restore-trigger
          aria-label={restorePillLabel}
          onclick={restoreDesktopMiniPlayer}
          class="focus-ring hover:bg-accent text-foreground flex h-9 items-center gap-2 rounded-full pr-2.5 pl-1.5 text-left transition-colors active:scale-[0.98] motion-reduce:transition-none"
        >
          <Cover
            artist={song.artist}
            title={song.title}
            coverUrl={song.coverUrl ?? null}
            size={24}
            corner={6}
            class="size-6 shrink-0"
          />
          {#if playbackStatus === 'playing'}
            <PlaybackEqualizer playing class="text-primary shrink-0" />
          {/if}
          <span class="text-xs font-medium whitespace-nowrap">Show player</span>
        </button>
        <span aria-hidden="true" class="bg-border h-4 w-px shrink-0"></span>
        <button
          type="button"
          data-mh-mini-restore-toggle
          class={cn(
            transportGlyphClass,
            'focus-ring hover:bg-accent flex size-9 shrink-0 items-center justify-center rounded-full transition-colors motion-reduce:transition-none'
          )}
          onclick={(e) => {
            blurAfterPointerClick(e);
            playerStore.togglePlay();
          }}
          aria-label={transportPlayAriaLabel(playbackStatus)}
        >
          {#if isBusy}
            <PlaybackSpinner class="size-4" />
          {:else if playbackStatus === 'failed'}
            <RotateCw class="size-4" strokeWidth={2} />
          {:else if playbackStatus === 'playing'}
            <Pause class="size-4" fill="currentColor" />
          {:else}
            <Play class="size-4 translate-x-px" fill="currentColor" />
          {/if}
        </button>
      </div>
    {/if}
  {:else if isMobile.current}
    <!-- Compact: a glass capsule, 56px, docked 8px above the tab bar / decision toolbar
         (--mh-player-bottom). No progress line and no close button — Hide player is in the
         long-press menu and in Now Playing's ⋯ menu. touch-none so a swipe up reaches us instead
         of scrolling nothing. -->
    <div
      bind:this={barEl}
      role="group"
      aria-label="Now playing"
      use:longpress={{
        onlongpress: (p) =>
          openMenuAt(p, barEl?.querySelector<HTMLElement>('[data-mh-np-opener]') ?? null)
      }}
      oncontextmenu={onContextMenu}
      use:playerSwipe={{
        disabled: menuOpen,
        onnext: () =>
          skipThenRecentre(() => {
            if (playerStore.hasNext) playerStore.playNext();
          }),
        onprevious: () => skipThenRecentre(() => playerStore.playPrevious()),
        onopen: openNowPlaying,
        ondrag: dragTrack,
        onsettle: settleTrack
      }}
      class="mh-mini-enter mh-glass mh-chrome fixed right-[max(16px,env(safe-area-inset-right))] bottom-(--mh-player-bottom) left-[max(16px,env(safe-area-inset-left))] z-40 flex h-(--mh-player-h) touch-none items-center rounded-full pr-1 select-none"
      out:fly={miniExit()}
      {@attach glassSurface(barGlass)}
    >
      {#if deviceLine}
        <!-- The music is on another device: the art and the title open Now Playing as usual, and
             the line under the title ("Playing on iPhone") is a target of its own — the lower
             half of the text column, 28pt at the smallest bar — that opens the device picker.
             The art is a pointer target only; the title is the keyboard stop for the same place. -->
        <div
          class="grid h-full min-w-0 flex-1 grid-cols-[auto_minmax(0,1fr)] grid-rows-2 gap-x-3 pl-3.5"
        >
          <button
            type="button"
            tabindex="-1"
            aria-hidden="true"
            onclick={openNowPlaying}
            data-mh-np-opener
            {...prefetchNowPlaying}
            class="row-span-2 self-center rounded-md focus-visible:outline-hidden"
          >
            <Cover
              artist={song.artist}
              title={song.title}
              coverUrl={song.coverUrl ?? null}
              size={36}
              corner={9}
              class="size-9 shrink-0"
            />
          </button>
          <button
            type="button"
            onclick={openNowPlaying}
            data-mh-np-opener
            {...prefetchNowPlaying}
            aria-label={`${song.title} by ${song.artist} — Open now playing`}
            class="text-subheadline focus-visible:ring-ring flex min-w-0 items-end rounded-md text-left font-semibold focus-visible:ring-2 focus-visible:outline-hidden"
          >
            <span class="truncate">{song.title}</span>
          </button>
          <DevicePicker>
            {#snippet trigger(props)}
              <button
                {...props}
                type="button"
                aria-label={`${deviceLine}. Choose a device`}
                aria-busy={transferring ? 'true' : undefined}
                class={cn(
                  'text-footnote focus-visible:ring-ring flex min-w-0 items-start gap-1 rounded-md text-left focus-visible:ring-2 focus-visible:outline-hidden',
                  deviceTone
                )}
              >
                {#if transferring}
                  <Loader2
                    class="mt-0.5 size-3.5 shrink-0 animate-spin motion-reduce:animate-none"
                    aria-hidden="true"
                  />
                {:else}
                  <DeviceIcon class="mt-0.5 size-3.5 shrink-0" />
                {/if}
                <span class="truncate">{deviceLine}</span>
              </button>
            {/snippet}
          </DevicePicker>
        </div>
      {:else}
        <!-- The bar's main target: art + titles, stretching to the transport. It owns the leading
             inset, so the capsule's rounded end opens Now Playing too.
             The art sits in the capsule's end cap the way Apple Music's does: a 36px square with a
             quarter-size 9px radius, 14px in from the leading edge. That puts its corner curves
             roughly concentric with the cap's semicircle, with about the same gap there as above and
             below the art. A 40px square with 6px corners at 8px came within ~3px of the capsule at
             its corners and read as a hard square pushed into a round end. -->
        <div class="grid h-full min-w-0 flex-1 overflow-hidden rounded-full">
          {#key song.id}
            <button
              bind:this={trackEl}
              in:trackSlideIn={{ step: playerStore.trackStep }}
              out:trackSlideOut={{ step: playerStore.trackStep }}
              type="button"
              onclick={openNowPlaying}
              data-mh-np-opener
              {...prefetchNowPlaying}
              class="focus-visible:ring-ring col-start-1 row-start-1 flex min-w-0 items-center gap-3 rounded-full pl-3.5 text-left focus-visible:ring-2 focus-visible:outline-hidden focus-visible:ring-inset"
            >
              <Cover
                artist={song.artist}
                title={song.title}
                coverUrl={song.coverUrl ?? null}
                size={36}
                corner={9}
                class="size-9 shrink-0"
              />
              <!-- data-mh-lcd: under the hardware skin (#lib/hardware/app-skin.css) the titles are a
                   line of LCD; it styles nothing otherwise. -->
              <span data-mh-lcd class="flex min-w-0 flex-col">
                <span class="text-subheadline truncate font-semibold">{song.title}</span>
                <span class="text-footnote flex min-w-0 items-center gap-1.5">
                  <span
                    class={cn(
                      'min-w-0 truncate',
                      playbackStatus === 'failed'
                        ? 'text-destructive-text'
                        : 'text-muted-foreground'
                    )}
                  >
                    {statusLabel ?? song.artist}
                  </span>
                  {#if sleepTimerStatus}
                    <span
                      data-mh-sleep-timer-indicator=""
                      class="text-primary inline-flex shrink-0 items-center gap-0.5 font-medium tabular-nums"
                    >
                      <Moon class="size-3 shrink-0" aria-hidden="true" />
                      <span>{sleepTimerStatus}</span>
                    </span>
                  {/if}
                </span>
              </span>
              <span class="sr-only">— Open now playing</span>
            </button>
          {/key}
        </div>
      {/if}
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-11 shrink-0')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          playerStore.togglePlay();
        }}
        aria-label={transportPlayAriaLabel(playbackStatus)}
      >
        {#if isBusy}
          <PlaybackSpinner class="size-6" />
        {:else if playbackStatus === 'failed'}
          <RotateCw class="size-6" strokeWidth={2} />
        {:else if playbackStatus === 'playing'}
          <Pause class="size-6" fill="currentColor" strokeWidth={1.5} />
        {:else}
          <Play class="size-6 translate-x-px" fill="currentColor" strokeWidth={1.5} />
        {/if}
      </Button>
      <Button
        variant="ghost"
        size="icon"
        class={cn(transportGlyphClass, 'size-11 shrink-0 disabled:opacity-40')}
        onclick={(e) => {
          blurAfterPointerClick(e);
          playerStore.playNext();
        }}
        disabled={!playerStore.hasNext}
        aria-label="Next track"
      >
        <FastForward class="size-6" fill="currentColor" strokeWidth={1.5} />
      </Button>
      <MoreActionsButton
        label="More actions"
        expanded={menuOpen}
        onclick={openMenuFromButton}
        class={cn(transportGlyphClass, 'mr-1 size-9 shrink-0')}
        iconClass="size-5"
      />

      <DropdownMenu.Root bind:open={menuOpen}>
        <!-- Invisible anchor at the finger or overflow button; never a tap target of its own. -->
        <DropdownMenu.Trigger>
          {#snippet child({ props })}
            <span
              {...props}
              tabindex="-1"
              aria-hidden="true"
              class="pointer-events-none absolute size-px"
              style="left: {menuPoint.x}px; top: {menuPoint.y}px"
            ></span>
          {/snippet}
        </DropdownMenu.Trigger>
        <DropdownMenu.Content
          detached
          bind:ref={menuContentEl}
          side="top"
          align="center"
          sideOffset={8}
          class="w-60 pointer-coarse:w-72"
          onCloseAutoFocus={(e) => {
            if (dismissingFromMenu) {
              e.preventDefault();
              return;
            }
            if (!menuReturnTarget?.isConnected) return;
            e.preventDefault();
            menuReturnTarget.focus({ preventScroll: true });
          }}
        >
          {#if librarySong}
            {#if online}
              <div class="flex items-center justify-between gap-3 px-2.5 py-1.5">
                <span class="text-muted-foreground text-xs font-medium">Rate track</span>
                <StarRating
                  value={rating}
                  size="sm"
                  label="Rate {song.title}"
                  onchange={(next) => void updateRating(next)}
                />
              </div>
              <DropdownMenu.Separator />
            {/if}
            <DropdownMenu.Group>
              <DropdownMenu.Item onSelect={toggleLike}>
                {#if isLiked}
                  <HeartOff /> Remove from favourites
                {:else}
                  <Heart /> Add to favourites
                {/if}
              </DropdownMenu.Item>
              <DropdownMenu.Item
                onSelect={() =>
                  void goto(`/library?album=${encodeURIComponent(albumKeyForSong(librarySong))}`)
                }
              >
                <Disc3 /> Go to album
              </DropdownMenu.Item>
              <DropdownMenu.Item
                onSelect={() =>
                  void goto(`/library?artist=${encodeURIComponent(artistOf(librarySong))}`)
                }
              >
                <Mic2 /> Go to artist
              </DropdownMenu.Item>
            </DropdownMenu.Group>
            <DropdownMenu.Separator />
          {/if}
          {#if playerStore.sleepTimerAvailable}
            <DropdownMenu.Group>
              <SleepTimerSubmenu />
            </DropdownMenu.Group>
            <DropdownMenu.Separator />
          {/if}
          <DropdownMenu.Item onSelect={dismissCompactMiniPlayer}>
            <EyeOff /> Hide player
          </DropdownMenu.Item>
        </DropdownMenu.Content>
      </DropdownMenu.Root>
    </div>
  {:else}
    <!-- md+: the macOS Music bar — transport leading, now-playing centre with a seek line,
         actions trailing — centred over the page, 12px off the bottom. -->
    <div
      bind:this={wideBarEl}
      data-mh-mini="wide"
      class="mh-mini-enter mh-glass mh-chrome fixed bottom-3 left-1/2 z-40 w-[calc(100%-1.5rem)] max-w-4xl -translate-x-1/2 overflow-hidden rounded-2xl"
      out:fly={miniExit()}
      {@attach glassSurface(barGlass)}
    >
      <div class="flex h-16 items-center gap-3 px-4">
        <!-- LEFT: transport. Apple Music bar style: naked solid glyphs, no hover
             wash (a translucent circle reads as smudge in dark mode) — feedback
             is press-scale on the glyph itself. -->
        <div data-mh-transport="" class="flex shrink-0 items-center gap-1">
          <Button
            variant="ghost"
            size="icon"
            class={cn(transportGlyphClass, 'size-9 shrink-0 disabled:opacity-30')}
            onclick={(e) => {
              blurAfterPointerClick(e);
              playerStore.playPrevious();
            }}
            disabled={!playerStore.hasPrevious}
            aria-label="Previous track"
          >
            <Rewind class="size-5" fill="currentColor" />
          </Button>

          <Button
            variant="ghost"
            size="icon"
            class={cn(transportGlyphClass, 'size-9 shrink-0')}
            onclick={(e) => {
              blurAfterPointerClick(e);
              playerStore.togglePlay();
            }}
            aria-label={transportPlayAriaLabel(playbackStatus)}
          >
            {#if isBusy}
              <PlaybackSpinner class="size-5.5" />
            {:else if playbackStatus === 'failed'}
              <RotateCw class="size-5.5" strokeWidth={2} />
            {:else if playbackStatus === 'playing'}
              <Pause class="size-5.5" fill="currentColor" />
            {:else}
              <Play class="size-5.5 translate-x-px" fill="currentColor" />
            {/if}
          </Button>

          <Button
            variant="ghost"
            size="icon"
            class={cn(transportGlyphClass, 'size-9 shrink-0 disabled:opacity-30')}
            onclick={(e) => {
              blurAfterPointerClick(e);
              playerStore.playNext();
            }}
            disabled={!playerStore.hasNext}
            aria-label="Next track"
          >
            <FastForward class="size-5" fill="currentColor" />
          </Button>
        </div>

        <!-- CENTER: now-playing, LEFT-aligned — art + title/artist with a slim seek
             line directly under it (Apple-Music compact bar). -->
        <div class="flex min-w-0 flex-1 flex-col items-start justify-center gap-1">
          <!-- data-mh-mini-track: the hardware skin stretches this cell so its LCD spans the column. -->
          <div data-mh-mini-track class="-m-1 grid max-w-full min-w-0 overflow-hidden p-1">
            {#key song.id}
              <button
                in:trackSlideIn={{ step: playerStore.trackStep }}
                out:trackSlideOut={{ step: playerStore.trackStep }}
                type="button"
                onclick={openNowPlaying}
                data-mh-np-opener
                {...prefetchNowPlaying}
                class="group/np focus-visible:ring-ring col-start-1 row-start-1 flex max-w-full min-w-0 items-center gap-2.5 rounded-md px-1.5 py-0.5 text-left focus-visible:ring-2 focus-visible:outline-hidden"
              >
                <!-- Album art with an Apple-Music-style enlarge affordance: the cover
                     eases up a touch and a dim scrim + expand glyph fade in on hover.
                     Tailwind's hover/group-hover variants are already gated behind
                     @media (hover: hover); motion-reduce drops the easing to a snap. -->
                <span class="relative block size-9 shrink-0 overflow-hidden rounded-[4px]">
                  <Cover
                    artist={song.artist}
                    title={song.title}
                    coverUrl={song.coverUrl ?? null}
                    size={36}
                    corner={4}
                    class="size-9 transition-transform duration-200 ease-[cubic-bezier(0.23,1,0.32,1)] group-hover/np:scale-[1.08] motion-reduce:transition-none"
                  />
                  <span
                    class="pointer-events-none absolute inset-0 grid place-items-center bg-black/45 opacity-0 transition-opacity duration-150 ease-out group-hover/np:opacity-100 motion-reduce:transition-none"
                    aria-hidden="true"
                  >
                    <Maximize2
                      class="size-4 scale-90 text-white transition-transform duration-150 ease-[cubic-bezier(0.23,1,0.32,1)] group-hover/np:scale-100 motion-reduce:transition-none"
                    />
                  </span>
                </span>
                <span data-mh-lcd class="flex min-w-0 flex-col">
                  <span class="text-nav truncate leading-tight font-medium">{song.title}</span>
                  <span
                    class={cn(
                      'text-nav-xs truncate leading-tight',
                      playbackStatus === 'failed'
                        ? 'text-destructive-text'
                        : 'text-muted-foreground'
                    )}
                  >
                    {statusLabel ?? subtitle}
                  </span>
                </span>
                <span class="sr-only">— Open now playing</span>
              </button>
            {/key}
          </div>

          <!-- Slim seek line under the now-playing block; thickens on hover/focus/drag so
               it's easy to grab and drag. The visible line stays 12px tall; an invisible
               `after:` pseudo-element (the same expanded-hit-region pattern as ui/switch) grows
               the real hit target to 28px without widening the row it sits in. It needs its
               horizontal insets as well: with only `inset-y` it is 0px wide and catches nothing. -->
          <div
            bind:this={seekEl}
            role="slider"
            tabindex="0"
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={Math.round(progress * 100)}
            aria-valuetext={`${formatElapsed(playerStore.currentTime)} of ${formatDuration(playerStore.duration)}`}
            aria-label="Seek"
            aria-disabled={!canSeek || undefined}
            class={cn(
              "group/seek relative flex h-3 w-full max-w-[440px] cursor-pointer touch-none items-center rounded-full select-none after:absolute after:inset-x-0 after:-inset-y-2 after:content-['']",
              mediaFocusRingClass
            )}
            onpointerdown={onSeekPointerDown}
            onpointermove={onSeekPointerMove}
            onpointerup={onSeekPointerUp}
            onpointercancel={onSeekPointerUp}
            onlostpointercapture={onSeekPointerUp}
            onkeydown={onSeekKeyDown}
            {@attach glassSeek(() => progress)}
          >
            <div
              class={cn(
                'bg-slider-track relative h-[3px] w-full overflow-hidden rounded-full transition-[height] duration-150 ease-out group-hover/seek:h-[7px] group-focus-visible/seek:h-[7px] motion-reduce:transition-none forced-colors:border forced-colors:border-[CanvasText]',
                seekDragging && 'h-[7px]'
              )}
            >
              <div
                class="bg-foreground group-hover/seek:bg-primary group-focus-visible/seek:bg-primary absolute inset-0 origin-left rounded-full transition-colors"
                style="transform: scaleX({progress})"
              ></div>
              {#if isBusy}
                <span
                  aria-hidden="true"
                  class="mh-buffer-shimmer via-foreground/40 pointer-events-none absolute inset-y-0 left-0 w-2/5 rounded-full bg-linear-to-r from-transparent to-transparent"
                ></span>
              {/if}
            </div>
            <div
              aria-hidden="true"
              class={cn(
                'border-ring pointer-events-none absolute size-2.5 -translate-x-1/2 rounded-full border bg-white shadow-sm transition-transform duration-150 group-hover/seek:scale-125 group-focus-visible/seek:scale-125 motion-reduce:transition-none',
                seekDragging && 'scale-125'
              )}
              style="left: {progress * 100}%"
            ></div>
          </div>
        </div>

        <!-- RIGHT: actions -->
        <div class="flex shrink-0 items-center gap-1">
          <SongTransportSleepTimerPill side="top" align="end" />
          <!-- One slot for where the music plays: the device line while it plays elsewhere, else
               the Devices glyph and this device's volume. It keeps one width with a mouse (the
               glyph and the volume together), so Play moving the music here, or the library
               arriving, never slides Favourite and Lyrics sideways under the pointer. -->
          <div
            class={cn(
              'flex min-w-0 items-center justify-end gap-1.5',
              castActive ? 'pointer-fine:min-w-[138px]' : 'pointer-fine:w-[138px]'
            )}
          >
            <!-- Where the music is when it is not here, or — quietly, as a glyph — the way to send
               it somewhere else when another device or Cast receiver is available. -->
            {#if castActive}
              <DevicePicker align="end">
                {#snippet trigger(props)}
                  <button
                    {...props}
                    type="button"
                    aria-label={`${deviceLine}. Choose a device`}
                    aria-busy={castConnecting ? 'true' : undefined}
                    title={deviceLine}
                    {...bareTrigger()}
                    class="bg-primary text-primary-foreground focus-visible:ring-ring relative flex h-8 max-w-44 min-w-0 shrink-0 items-center gap-1.5 rounded-full px-3 text-xs font-semibold transition-colors focus-visible:ring-2 focus-visible:outline-hidden"
                  >
                    {#if castConnecting}
                      <Loader2
                        class="size-4 shrink-0 animate-spin motion-reduce:animate-none"
                        aria-hidden="true"
                      />
                    {:else}
                      <Cast class="size-4 shrink-0" aria-hidden="true" />
                    {/if}
                    <span class="truncate">{devicePlace}</span>
                  </button>
                {/snippet}
              </DevicePicker>
            {:else if deviceLine}
              <DevicePicker align="end">
                {#snippet trigger(props)}
                  <button
                    {...props}
                    type="button"
                    aria-label={`${deviceLine}. Choose a device`}
                    aria-busy={transferring ? 'true' : undefined}
                    title={deviceLine}
                    {...bareTrigger()}
                    class={cn(
                      'focus-visible:ring-ring pointer-fine:hover:bg-accent relative flex h-8 max-w-40 min-w-0 items-center gap-1.5 rounded-full px-2 text-xs focus-visible:ring-2 focus-visible:outline-hidden',
                      transferring && 'bg-primary/10',
                      deviceTone
                    )}
                  >
                    {#if transferring}
                      <Loader2
                        class="size-4 shrink-0 animate-spin motion-reduce:animate-none"
                        aria-hidden="true"
                      />
                    {:else}
                      <DeviceIcon class="size-4 shrink-0" />
                    {/if}
                    <span class="truncate">{devicePlace}</span>
                  </button>
                {/snippet}
              </DevicePicker>
            {:else if showOutputPicker}
              <DevicePicker align="end">
                {#snippet trigger(props)}
                  <button
                    {...props}
                    type="button"
                    aria-label="Devices"
                    title="Play on"
                    {...bareTrigger()}
                    class="text-muted-foreground hover:text-foreground focus-visible:ring-ring flex size-8 shrink-0 items-center justify-center rounded-md focus-visible:ring-2 focus-visible:outline-hidden"
                  >
                    <MonitorSpeaker class="size-4" />
                  </button>
                {/snippet}
              </DevicePicker>
            {/if}
            <!-- Mouse/trackpad only: a plain in-app slider is not the platform's volume control on
               touch, where the hardware buttons already do that job (Apple discourages an
               in-app volume slider on mobile). Gated on pointer precision, not viewport width, so
               a touch-first iPad in this width range hides it too. -->
            <!-- This device's volume (or active Cast receiver volume), hidden while another
               MusicHoarder Connect session plays remotely. -->
            <div
              class={cn(
                'hidden items-center gap-1.5',
                (castActive || (!playbackSync.showsSession && !transferring)) && 'pointer-fine:flex'
              )}
            >
              <Button
                variant="ghost"
                size="icon"
                class="text-muted-foreground hover:text-foreground size-8 shrink-0"
                onclick={() => playerStore.toggleMute()}
                aria-label={playerStore.volume === 0 ? 'Unmute' : 'Mute'}
              >
                {#if playerStore.volume === 0}
                  <VolumeX class="size-4" />
                {:else}
                  <Volume2 class="size-4" />
                {/if}
              </Button>
              <div
                bind:this={volumeEl}
                role="slider"
                tabindex="0"
                aria-valuemin={0}
                aria-valuemax={100}
                aria-valuenow={Math.round(playerStore.volume * 100)}
                aria-valuetext={`Volume ${Math.round(playerStore.volume * 100)}%`}
                aria-label="Volume"
                class={cn(
                  "group relative flex h-3 w-16 shrink-0 cursor-pointer touch-none items-center rounded-full select-none after:absolute after:inset-x-0 after:-inset-y-2 after:content-['']",
                  mediaFocusRingClass
                )}
                onpointerdown={onVolumePointerDown}
                onpointermove={onVolumePointerMove}
                onkeydown={onVolumeKeyDown}
                {@attach glassSlider(() => playerStore.volume)}
              >
                <div
                  class="bg-slider-track relative h-1 w-full overflow-hidden rounded-full forced-colors:border forced-colors:border-[CanvasText]"
                >
                  <div
                    class="bg-foreground group-hover:bg-primary group-focus-visible:bg-primary absolute inset-0 origin-left rounded-full transition-colors"
                    style="transform: scaleX({playerStore.volume})"
                  ></div>
                </div>
                <div
                  aria-hidden="true"
                  class="border-ring pointer-events-none absolute size-2.5 -translate-x-1/2 rounded-full border bg-white shadow-sm transition-transform duration-150 group-hover:scale-125 group-focus-visible:scale-125 motion-reduce:transition-none"
                  style="left: {playerStore.volume * 100}%"
                ></div>
              </div>
            </div>
          </div>
          {#if canLike}
            <!-- Disabled, not missing, until the song's library row arrives (a session picked up
                 before the library loaded): its arrival must not move the buttons beside it. -->
            {#if !streamsFromCatalog}
              <StarRating
                value={rating}
                size="xs"
                disabled={!librarySong || !online}
                label="Rate {song.title}"
                onchange={(next) => void updateRating(next)}
                class="hidden lg:inline-flex"
              />
            {/if}
            <FavouriteButton
              liked={isLiked}
              class="{isLiked
                ? 'text-primary hover:text-primary'
                : 'text-muted-foreground hover:text-foreground'} size-8 shrink-0 enabled:active:scale-90"
              disabled={!librarySong && !catalogTrack}
              onclick={toggleLike}
            />
          {/if}
          {#if playerStore.currentSong}
            <Button
              variant="ghost"
              size="icon"
              class="text-muted-foreground hover:text-foreground size-8"
              onclick={openLyrics}
              data-mh-np-opener
              {...prefetchNowPlaying}
              aria-label="Lyrics"
            >
              <Quote class="size-4" />
            </Button>
          {/if}

          <Button
            variant="ghost"
            size="icon"
            class="text-muted-foreground hover:text-foreground size-8 shrink-0"
            onclick={dismissDesktopMiniPlayer}
            aria-label="Hide player"
          >
            <X class="size-4" />
          </Button>
        </div>
      </div>
    </div>
  {/if}
  <span class="sr-only" role="status" aria-live="polite" aria-atomic="true">
    {statusLabel ?? ''}
  </span>
{/if}

<style>
  /* Strong ease-out curve (per Emil Kowalski) — punchier than the stock CSS easings. */
  /* Touch only `transform` (the vertical rise) + opacity. On md+ the bar is
     centered via Tailwind's `translate: -50%` (the standalone `translate`
     property, independent of `transform`), so animating `transform` here
     composes with it instead of overwriting the horizontal centering. */
  .mh-mini-enter {
    animation: mh-mini-rise 280ms cubic-bezier(0.23, 1, 0.32, 1) both;
  }

  @keyframes mh-mini-rise {
    from {
      transform: translateY(8px);
      opacity: 0;
    }
    to {
      transform: translateY(0);
      opacity: 1;
    }
  }

  @media (prefers-reduced-motion: reduce) {
    .mh-mini-enter {
      animation: none;
    }
  }
</style>

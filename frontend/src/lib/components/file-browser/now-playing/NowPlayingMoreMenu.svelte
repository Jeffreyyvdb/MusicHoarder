<script lang="ts">
  import {
    Disc3,
    ExternalLink,
    EyeOff,
    Flag,
    Trash2,
    GitCompareArrows,
    ListMusic,
    ListPlus,
    Loader2,
    MicVocal,
    RefreshCw,
    Settings2,
    Share,
    Sparkles,
    Timer
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import type { ApiSong } from '#lib/api-client.ts';
  import type { AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import {
    shareSheet,
    shareSongTarget,
    type ShareAlbumInfo
  } from '#lib/stores/share-sheet.svelte.ts';
  import { offlineStore } from '#lib/stores/offline.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import LyricsSubmenu from './LyricsSubmenu.svelte';
  import NowPlayingMoreMenuShell from './NowPlayingMoreMenuShell.svelte';
  import PlaybackSpeedSubmenu from './PlaybackSpeedSubmenu.svelte';
  import SleepTimerSubmenu from './SleepTimerSubmenu.svelte';
  import VideoSubmenu from './VideoSubmenu.svelte';
  import { videoProblem, type SongVideo } from './song-video.svelte';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  /**
   * Now Playing's one ⋯ menu, top-right in every mode. Three groups, one level of submenus, and
   * anything unavailable is left out rather than disabled:
   *
   *   Add to playlist… · Go to album · Go to artist
   *   Share…                                                    (admin)
   *   Lyrics › · Music video › · Playback speed › · Sleep timer › · Hide player
   *   Report wrong download… · Remove from library…             (your own song, see songFixes)
   *
   * Lyrics › gathers what used to be lg-only or buried in the compare split — the view, Synced /
   * Plain, the player's default source, Compare, the AI run, the timing check, the LRCLIB
   * re-check and the source link — so a phone reaches all of it. Actions whose result shows in
   * the lyrics view switch to it first; the AI run asks first (its ellipsis promises that step).
   */
  type Props = {
    song: ApiSong;
    /** Album metadata for the Share sheet's album-level library access option. */
    album?: ShareAlbumInfo | null;
    isOwner: boolean;
    /** The song is the one loaded in the player (Hide player applies to it). */
    isCurrent: boolean;
    /** Whether the lyrics panel is currently mounted to show inline recheck feedback. */
    isLyricsVisible?: boolean;
    ai: AiLyrics;
    /** The document the lyrics viewer shows (AI or LRCLIB) — Synced / Plain acts on it. */
    viewerDoc: LyricsDoc;
    /** The stored LRCLIB lyrics — the timing check and the re-check act on these. */
    lrclibDoc: LyricsDoc;
    video: SongVideo;
    lrclibUrl: string | undefined;
    albumHref: string;
    artistHref: string;
    onGo: (href: string) => void;
    onShowLyrics: () => void;
    onCompare: () => void;
    /** "Improve with AI…": asks first (the run is a paid AI job), then starts it. */
    onEnhance: () => void;
    onManageVideo: () => void;
    /** "Add to playlist…": the host opens the sheet over Now Playing. */
    onAddToPlaylist: () => void;
    /** "Save queue as playlist…": the host opens the save-queue sheet over Now Playing. */
    onSaveQueueAsPlaylist?: () => void;
    /** "Report wrong download…": the host opens the report sheet over Now Playing. */
    onReport?: () => void;
    /** "Remove from library…": the host asks first. */
    onRemove?: () => void;
    onHidePlayer: () => void;
    class?: string;
  };
  const {
    song,
    album,
    isOwner,
    isCurrent,
    isLyricsVisible = true,
    ai,
    viewerDoc,
    lrclibDoc,
    video,
    lrclibUrl,
    albumHref,
    artistHref,
    onGo,
    onShowLyrics,
    onCompare,
    onEnhance,
    onManageVideo,
    onAddToPlaylist,
    onSaveQueueAsPlaylist,
    onReport,
    onRemove,
    onHidePlayer,
    class: className
  }: Props = $props();

  const online = $derived(offlineStore.canMutate);
  const recheckLabel = $derived(
    lrclibDoc.hasAny ? 'Look for synced lyrics' : 'Search for lyrics again'
  );
  const canRecheck = $derived(
    online && isOwner && !lrclibDoc.hasSynced && !ai.confirmedInstrumental
  );
  const canCheckTiming = $derived(online && isOwner && lrclibDoc.hasSynced);
  const canPickSource = $derived(online && isOwner && ai.canCompare);
  const canEnhance = $derived(online && ai.canEnhance);
  const showLrclibUrl = $derived(online && Boolean(lrclibUrl));
  const showTranslation = $derived(ai.hasTranslation && !ai.comparing);
  const hasLyricsExtra = $derived(
    canPickSource || canEnhance || canCheckTiming || canRecheck || showLrclibUrl
  );
  const showLyricsMenu = $derived(online || showTranslation || viewerDoc.canToggleSynced);
  const problem = $derived(videoProblem(video.info, video.infoUnavailable));
  // Non-admins see the section only when there is a record to say something about.
  // Offline, only a cached playable video has local controls to show.
  const showVideoMenu = $derived(
    online ? (isOwner && offersMusicSources()) || video.info !== null : video.playable
  );

  function openShare() {
    shareSheet.show(shareSongTarget(song, { album, nested: true }));
  }

  async function recheckLyrics() {
    const id = song.id;
    onShowLyrics();
    const outcome = await lrclibDoc.recheck();
    if (song.id !== id || outcome.status !== 'error') return;
    // LyricsPanel renders and announces lrclibDoc's inline error when mounted for lrclibDoc
    // (as the active viewer or in the compare split). Fall back to a toast if it cannot display it.
    const panelDisplaysLrclib =
      isLyricsVisible &&
      (viewerDoc === lrclibDoc || ai.comparing) &&
      !lrclibDoc.hasSynced &&
      !(ai.isInstrumental && !viewerDoc.hasAny);
    if (!panelDisplaysLrclib) {
      toast.error(
        outcome.message,
        outcome.retryable ? { description: 'Try again in a moment.' } : undefined
      );
    }
  }
</script>

{#snippet lyricsExtra()}
  {#if canPickSource}
    <DropdownMenu.RadioGroup
      value={ai.preferredSource}
      onValueChange={(v) => void ai.setPreferred(v === 'transcribed' ? 'transcribed' : 'lrclib')}
    >
      <DropdownMenu.RadioItem value="lrclib" disabled={ai.preferSaving}>
        Source: {lrclibDoc.sourceLabel}
      </DropdownMenu.RadioItem>
      <DropdownMenu.RadioItem value="transcribed" disabled={ai.preferSaving}>
        Source: AI-synced
      </DropdownMenu.RadioItem>
    </DropdownMenu.RadioGroup>
    <DropdownMenu.Separator />
  {/if}
  {#if canPickSource}
    <DropdownMenu.Item onSelect={onCompare}>
      <GitCompareArrows />
      Compare versions…
    </DropdownMenu.Item>
  {/if}
  {#if canEnhance}
    <DropdownMenu.Item disabled={ai.enhanceBusy} onSelect={onEnhance}>
      {#if ai.enhanceBusy}<Loader2 class="animate-spin" />{:else}<Sparkles />{/if}
      {ai.enhanceBusy ? 'Improving with AI…' : `${ai.enhanceLabel}…`}
    </DropdownMenu.Item>
  {/if}
  {#if canCheckTiming}
    <DropdownMenu.Item
      disabled={lrclibDoc.verifyState === 'checking'}
      onSelect={() => {
        onShowLyrics();
        void lrclibDoc.verifyTiming();
      }}
    >
      <Timer />
      Check timing
    </DropdownMenu.Item>
  {/if}
  {#if canRecheck}
    <DropdownMenu.Item
      disabled={lrclibDoc.recheckState === 'checking'}
      onSelect={() => void recheckLyrics()}
    >
      <RefreshCw />
      {recheckLabel}
    </DropdownMenu.Item>
  {/if}
  {#if showLrclibUrl && lrclibUrl}
    <DropdownMenu.Item>
      {#snippet child({ props })}
        <a {...props} href={lrclibUrl} target="_blank" rel="noopener noreferrer">
          <ExternalLink />
          View on {lrclibDoc.sourceLabel}
        </a>
      {/snippet}
    </DropdownMenu.Item>
  {/if}
{/snippet}

{#snippet videoBefore()}
  {#if problem}
    <DropdownMenu.Label
      class={cn(
        'text-footnote font-normal',
        problem.tone === 'destructive' ? 'text-destructive-text' : 'text-muted-foreground'
      )}
    >
      {problem.text}
    </DropdownMenu.Label>
  {:else if !video.info && isOwner}
    <DropdownMenu.Label class="text-footnote text-muted-foreground font-normal">
      No video attached
    </DropdownMenu.Label>
  {/if}
{/snippet}

{#snippet videoAfter()}
  <DropdownMenu.Item onSelect={onManageVideo}>
    <Settings2 />
    Manage video…
  </DropdownMenu.Item>
{/snippet}

<NowPlayingMoreMenuShell class={className}>
  <DropdownMenu.Group>
    {#if online}
      <DropdownMenu.Item onSelect={onAddToPlaylist}>
        <ListPlus />
        Add to playlist…
      </DropdownMenu.Item>
      {#if onSaveQueueAsPlaylist}
        <DropdownMenu.Item onSelect={onSaveQueueAsPlaylist}>
          <ListMusic />
          Save queue as playlist…
        </DropdownMenu.Item>
      {/if}
    {/if}
    <DropdownMenu.Item onSelect={() => onGo(albumHref)}>
      <Disc3 />
      Go to album
    </DropdownMenu.Item>
    <DropdownMenu.Item onSelect={() => onGo(artistHref)}>
      <MicVocal />
      Go to artist
    </DropdownMenu.Item>
  </DropdownMenu.Group>

  {#if online && isOwner}
    <DropdownMenu.Separator />
    <DropdownMenu.Group>
      <DropdownMenu.Item onSelect={openShare}>
        <Share />
        Share…
      </DropdownMenu.Item>
    </DropdownMenu.Group>
  {/if}

  <DropdownMenu.Separator />
  <DropdownMenu.Group>
    {#if showLyricsMenu}
      <LyricsSubmenu
        {viewerDoc}
        {showTranslation}
        lyricsView={ai.lyricsView}
        onLyricsViewChange={(v) => ai.setLyricsView(v)}
        {onShowLyrics}
        extra={hasLyricsExtra ? lyricsExtra : undefined}
      />
    {/if}

    {#if showVideoMenu}
      <VideoSubmenu
        playable={video.playable}
        before={online && (problem || (!video.info && isOwner)) ? videoBefore : undefined}
        after={online && isOwner ? videoAfter : undefined}
      />
    {/if}

    <PlaybackSpeedSubmenu />
    <SleepTimerSubmenu />

    {#if isCurrent}
      <DropdownMenu.Item onSelect={onHidePlayer}>
        <EyeOff />
        Hide player
      </DropdownMenu.Item>
    {/if}
  </DropdownMenu.Group>

  {#if online && (onReport || onRemove)}
    <DropdownMenu.Separator />
    <DropdownMenu.Group>
      {#if onReport}
        <DropdownMenu.Item variant="destructive" onSelect={onReport}>
          <Flag />
          Report wrong download…
        </DropdownMenu.Item>
      {/if}
      {#if onRemove}
        <DropdownMenu.Item variant="destructive" onSelect={onRemove}>
          <Trash2 />
          Remove from library…
        </DropdownMenu.Item>
      {/if}
    </DropdownMenu.Group>
  {/if}
</NowPlayingMoreMenuShell>

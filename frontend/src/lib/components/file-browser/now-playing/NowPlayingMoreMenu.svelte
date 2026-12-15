<script lang="ts">
  import {
    Disc3,
    ExternalLink,
    EyeOff,
    Flag,
    GitCompareArrows,
    ListPlus,
    Loader2,
    MicVocal,
    RefreshCw,
    Send,
    Settings2,
    Share,
    Sparkles,
    Timer,
    UserPlus
  } from '@lucide/svelte';
  import { toast } from 'svelte-sonner';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import type { ApiSong } from '#lib/api-client.ts';
  import type { AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import { findShareLink, shareLink, type ShareLink } from '#lib/share-links.ts';
  import { sendTo, sendToSong } from '#lib/stores/send-to.svelte.ts';
  import { cn } from '#lib/utils.ts';
  import LyricsSubmenu from './LyricsSubmenu.svelte';
  import NowPlayingMoreMenuShell from './NowPlayingMoreMenuShell.svelte';
  import PlaybackSpeedSubmenu from './PlaybackSpeedSubmenu.svelte';
  import VideoSubmenu from './VideoSubmenu.svelte';
  import { videoProblem, type SongVideo } from './song-video.svelte';

  /**
   * Now Playing's one ⋯ menu, top-right in every mode. Three groups, one level of submenus, and
   * anything unavailable is left out rather than disabled:
   *
   *   Add to playlist… · Go to album · Go to artist
   *   Share link… · Send to… · Share with a friend…           (admin)
   *   Lyrics › · Music video › · Playback speed › · Hide player
   *   Report wrong download…                                    (admin, a downloaded track)
   *
   * Lyrics › gathers what used to be lg-only or buried in the compare split — the view, Synced /
   * Plain, the player's default source, Compare, the AI run, the timing check, the LRCLIB
   * re-check and the source link — so a phone reaches all of it. Actions whose result shows in
   * the lyrics view switch to it first; the AI run asks first (its ellipsis promises that step).
   */
  type Props = {
    song: ApiSong;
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
    onShareWithFriend: () => void;
    /** "Add to playlist…": the host opens the sheet over Now Playing. */
    onAddToPlaylist: () => void;
    /** "Report wrong download…": the host opens the report sheet over Now Playing. */
    onReport?: () => void;
    onHidePlayer: () => void;
    class?: string;
  };
  const {
    song,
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
    onShareWithFriend,
    onAddToPlaylist,
    onReport,
    onHidePlayer,
    class: className
  }: Props = $props();

  const recheckLabel = $derived(
    lrclibDoc.hasAny ? 'Look for synced lyrics' : 'Search for lyrics again'
  );
  const canRecheck = $derived(isOwner && !lrclibDoc.hasSynced && !ai.confirmedInstrumental);
  const canCheckTiming = $derived(isOwner && lrclibDoc.hasSynced);
  const canPickSource = $derived(isOwner && ai.canCompare);
  const problem = $derived(videoProblem(video.info, video.infoUnavailable));
  // Non-admins see the section only when there is a record to say something about.
  const showVideoMenu = $derived(isOwner || video.info !== null);
  // Only a download can be reported and removed (see TrackRowMenu).
  const canReport = $derived(isOwner && song.originKind === 'Downloaded' && onReport != null);

  // Share link…: the same flow as the Listen menus (see share-links.ts). Opening the menu only
  // LOOKS for a link the song already has, so the tap can hand it to the share sheet inside its
  // activation; a link is minted only when Share link… is picked, never because the menu opened.
  let known = $state<{ id: number; link: ShareLink | null } | null>(null);

  function onOpenChange(open: boolean) {
    if (!open || !isOwner || known?.id === song.id) return;
    const id = song.id;
    void findShareLink([id], 'song').then((link) => {
      if (song.id === id) known = { id, link };
    });
  }

  function shareSong() {
    shareLink({ known: known?.id === song.id ? known.link : null, songId: song.id, scope: 'song' });
    // Whatever happens next, a link exists afterwards: look again on the next open.
    known = null;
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

<NowPlayingMoreMenuShell {onOpenChange} class={className}>
  <DropdownMenu.Group>
    <DropdownMenu.Item onSelect={onAddToPlaylist}>
      <ListPlus />
      Add to playlist…
    </DropdownMenu.Item>
    <DropdownMenu.Item onSelect={() => onGo(albumHref)}>
      <Disc3 />
      Go to album
    </DropdownMenu.Item>
    <DropdownMenu.Item onSelect={() => onGo(artistHref)}>
      <MicVocal />
      Go to artist
    </DropdownMenu.Item>
  </DropdownMenu.Group>

  {#if isOwner}
    <DropdownMenu.Separator />
    <DropdownMenu.Group>
      <DropdownMenu.Item onSelect={shareSong}>
        <Share />
        Share link…
      </DropdownMenu.Item>
      <DropdownMenu.Item onSelect={() => sendTo.show(sendToSong(song, { nested: true }))}>
        <Send />
        Send to…
      </DropdownMenu.Item>
      <DropdownMenu.Item onSelect={onShareWithFriend}>
        <UserPlus />
        Share with a friend…
      </DropdownMenu.Item>
    </DropdownMenu.Group>
  {/if}

  <DropdownMenu.Separator />
  <DropdownMenu.Group>
    <LyricsSubmenu
      {viewerDoc}
      showTranslation={ai.hasTranslation && !ai.comparing}
      lyricsView={ai.lyricsView}
      onLyricsViewChange={(v) => ai.setLyricsView(v)}
      {onShowLyrics}
    >
      {#snippet extra()}
        {#if canPickSource}
          <DropdownMenu.RadioGroup
            value={ai.preferredSource}
            onValueChange={(v) =>
              void ai.setPreferred(v === 'transcribed' ? 'transcribed' : 'lrclib')}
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
        {#if ai.canEnhance}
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
        {#if lrclibUrl}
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
    </LyricsSubmenu>

    {#if showVideoMenu}
      <VideoSubmenu playable={video.playable}>
        {#snippet before()}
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
        {#snippet after()}
          {#if isOwner}
            <DropdownMenu.Item onSelect={onManageVideo}>
              <Settings2 />
              Manage video…
            </DropdownMenu.Item>
          {/if}
        {/snippet}
      </VideoSubmenu>
    {/if}

    <PlaybackSpeedSubmenu />

    {#if isCurrent}
      <DropdownMenu.Item onSelect={onHidePlayer}>
        <EyeOff />
        Hide player
      </DropdownMenu.Item>
    {/if}
  </DropdownMenu.Group>

  {#if canReport}
    <DropdownMenu.Separator />
    <DropdownMenu.Group>
      <DropdownMenu.Item variant="destructive" onSelect={onReport}>
        <Flag />
        Report wrong download…
      </DropdownMenu.Item>
    </DropdownMenu.Group>
  {/if}
</NowPlayingMoreMenuShell>

<script lang="ts">
  import LyricsSubmenu from '#lib/components/file-browser/now-playing/LyricsSubmenu.svelte';
  import NowPlayingMoreMenuShell from '#lib/components/file-browser/now-playing/NowPlayingMoreMenuShell.svelte';
  import PlaybackSpeedSubmenu from '#lib/components/file-browser/now-playing/PlaybackSpeedSubmenu.svelte';
  import VideoSubmenu from '#lib/components/file-browser/now-playing/VideoSubmenu.svelte';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
  import type { SharePlaybackBridge } from '#lib/share-playback-bridge.ts';

  let {
    open = $bindable(true),
    hasLyricsMenu,
    viewerDoc,
    showTranslation,
    lyricsView,
    onLyricsViewChange,
    onShowLyrics,
    hasVideo,
    playback
  }: {
    open?: boolean;
    hasLyricsMenu: boolean;
    viewerDoc: LyricsDoc;
    showTranslation: boolean;
    lyricsView: 'original' | 'pronunciation' | 'translation';
    onLyricsViewChange: (v: 'original' | 'pronunciation' | 'translation') => void;
    onShowLyrics: () => void;
    hasVideo: boolean;
    playback?: SharePlaybackBridge;
  } = $props();
</script>

<NowPlayingMoreMenuShell
  bind:open
  class="focus-visible:ring-ring relative z-10 focus-visible:ring-2"
>
  {#if hasLyricsMenu}
    <LyricsSubmenu {viewerDoc} {showTranslation} {lyricsView} {onLyricsViewChange} {onShowLyrics} />
  {/if}
  {#if hasVideo}
    <VideoSubmenu playable />
  {/if}
  <PlaybackSpeedSubmenu {playback} />
</NowPlayingMoreMenuShell>

<script lang="ts" module>
  export type LyricsViewOption = 'original' | 'pronunciation' | 'translation';
</script>

<script lang="ts">
  import { MessageSquareQuote } from '@lucide/svelte';
  import type { Snippet } from 'svelte';
  import * as DropdownMenu from '#lib/components/ui/dropdown-menu/index.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';

  type Props = {
    viewerDoc: LyricsDoc;
    showTranslation?: boolean;
    lyricsView?: LyricsViewOption;
    onLyricsViewChange?: (view: LyricsViewOption) => void;
    onShowLyrics: () => void;
    extra?: Snippet;
  };
  const {
    viewerDoc,
    showTranslation = false,
    lyricsView = 'original',
    onLyricsViewChange,
    onShowLyrics,
    extra
  }: Props = $props();
</script>

<DropdownMenu.Sub>
  <DropdownMenu.SubTrigger>
    <MessageSquareQuote />
    Lyrics
  </DropdownMenu.SubTrigger>
  <DropdownMenu.SubContent class="min-w-56">
    {#if showTranslation}
      <DropdownMenu.RadioGroup
        value={lyricsView}
        onValueChange={(v) => {
          onLyricsViewChange?.(v as LyricsViewOption);
          onShowLyrics();
        }}
      >
        <DropdownMenu.RadioItem value="original">Show original</DropdownMenu.RadioItem>
        <DropdownMenu.RadioItem value="pronunciation">Pronunciation</DropdownMenu.RadioItem>
        <DropdownMenu.RadioItem value="translation">Translation</DropdownMenu.RadioItem>
      </DropdownMenu.RadioGroup>
      {#if viewerDoc.canToggleSynced || extra}
        <DropdownMenu.Separator />
      {/if}
    {/if}
    {#if viewerDoc.canToggleSynced}
      <DropdownMenu.RadioGroup
        value={viewerDoc.showSynced ? 'synced' : 'plain'}
        onValueChange={(v) => {
          viewerDoc.setShowSynced(v === 'synced');
          onShowLyrics();
        }}
      >
        <DropdownMenu.RadioItem value="synced">Synced</DropdownMenu.RadioItem>
        <DropdownMenu.RadioItem value="plain">Plain</DropdownMenu.RadioItem>
      </DropdownMenu.RadioGroup>
      {#if extra}
        <DropdownMenu.Separator />
      {/if}
    {/if}
    {#if extra}
      {@render extra()}
    {/if}
  </DropdownMenu.SubContent>
</DropdownMenu.Sub>

<script lang="ts">
  import DiscoverPlaylistCard from '#lib/components/discover/DiscoverPlaylistCard.svelte';
  import PlaylistCard from '#lib/components/spotify/PlaylistCard.svelte';
  import VideoLyricsOverlay from '#lib/components/file-browser/now-playing/VideoLyricsOverlay.svelte';
  import InboxDecisionBar from '#lib/components/v2/inbox/InboxDecisionBar.svelte';
  import * as Tooltip from '#lib/components/ui/tooltip/index.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';

  // The surfaces glass-surfaces-probe.mjs cannot reach in the running app, because they need data
  // the app only has with a Spotify link, a music video or an open review: each with fake props, over
  // bright art so a glass surface has something to bend. The probe copies this file to
  // src/routes/glass-surfaces-fixture/+page.svelte for the run and removes it afterwards.
  const art =
    'linear-gradient(135deg, #ff6a3d 0%, #ffd23f 30%, #3ddc97 60%, #3d8bff 100%), repeating-linear-gradient(90deg, #0000 0 12px, #0003 12px 24px)';
  const discover = {
    id: 'fx-1',
    title: 'Fixture playlist',
    description: null,
    coverUrl: null,
    trackCount: 12,
    followers: 1200,
    creatorName: 'Fixture',
    subscribed: false,
    sourceId: null,
    autoSync: null
  };
  const spotify = {
    spotifyId: 'fx-2',
    name: 'Fixture mix',
    imageUrl: null,
    trackCount: 30,
    ownerName: 'Fixture'
  };
  const doc = { loadState: 'done', synced: '', plain: '', retry() {} } as unknown as LyricsDoc;
</script>

<div class="min-h-screen p-6" style:background={art}>
  <span hidden data-fixture-stamp="__STAMP__"></span>
  <div class="grid max-w-md grid-cols-2 gap-4">
    <div data-fixture="discover-card">
      <DiscoverPlaylistCard
        playlist={discover}
        href="#discover"
        onQuickSubscribe={() => undefined}
      />
    </div>
    <div data-fixture="spotify-card">
      <PlaylistCard playlist={spotify} href="#spotify" onAddToWishlist={() => undefined} />
    </div>
  </div>

  <div data-fixture="lyrics-overlay" class="mt-8 max-w-md bg-black/40 p-6 text-center">
    <VideoLyricsOverlay {doc} currentTimeMs={null} error />
  </div>

  <div class="mt-8 flex justify-center">
    <div data-fixture="badges">
      <Badge>Default</Badge>
      <Badge variant="secondary">Secondary</Badge>
      <Badge variant="warning">Warning</Badge>
    </div>
    <Tooltip.Provider>
      <Tooltip.Root>
        <Tooltip.Trigger class="rounded-md bg-white/70 px-3 py-1.5 text-sm">Trigger</Tooltip.Trigger
        >
        <Tooltip.Content side="bottom">A tooltip over bright art</Tooltip.Content>
      </Tooltip.Root>
    </Tooltip.Provider>
  </div>

  <InboxDecisionBar label="Review decision">
    <button type="button" class="h-11 rounded-full px-4">Reject</button>
    <button type="button" class="ml-auto h-11 rounded-full px-4">Accept</button>
  </InboxDecisionBar>
</div>

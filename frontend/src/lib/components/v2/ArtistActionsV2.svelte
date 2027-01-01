<script lang="ts">
  import { Ellipsis, Play } from '@lucide/svelte';
  import { Button } from '#lib/components/ui/button/index.ts';
  import ShuffleToggle from '#lib/components/v2/ShuffleToggle.svelte';
  import type { ShuffleScope } from '#lib/shuffle-prefs.ts';
  import LazyDropdownMenu from '#lib/components/ui/dropdown-menu/LazyDropdownMenu.svelte';
  import { Spinner } from '#lib/components/ui/spinner/index.ts';
  import { StableLabel } from '#lib/components/ui/stable-label/index.ts';
  import type { ArtistReleaseKind } from '#lib/api-client.ts';
  import {
    ALL_KINDS,
    followSummary,
    KIND_PLURAL,
    toggleReleaseKind
  } from '#lib/artist-discography.ts';
  import type { ArtistPageState } from '#lib/stores/artist-page.svelte.ts';

  type Props = {
    /** The catalog side, for an admin; null hides Follow and its menu. */
    page: ArtistPageState | null;
    canPlay: boolean;
    /** Not known yet whether there is anything to play: Play holds its place, disabled, beside Shuffle. */
    playPending?: boolean;
    onplay: () => void;
    shuffleScope: ShuffleScope;
  };
  const { page, canPlay, playPending = false, onplay, shuffleScope }: Props = $props();

  const follow = $derived(page?.follow ?? null);
  // Follow needs a catalog artist the page trusts; until then the button waits rather than guessing.
  const canFollow = $derived(Boolean(page && (follow || page.catalogArtistId)));

  function toggleKind(kind: ArtistReleaseKind, on: boolean) {
    const next = follow && toggleReleaseKind(follow.releaseKinds, kind, on);
    if (next) void page?.updateFollow({ releaseKinds: next });
  }

  const FOLLOW_LABELS = ['Follow', 'Following'] as const;
</script>

<!-- Spotify's artist row: the big round Play, Shuffle beside it, then Follow and More. Play is the
     page's one prominent action; Follow is an outlined pill that says what it is doing. -->
<div class="flex items-center gap-3 px-4 md:gap-4 md:px-0">
  {#if canPlay || playPending}
    <button
      type="button"
      class="bg-primary text-primary-foreground focus-visible:ring-ring grid size-14 shrink-0 place-items-center rounded-full shadow-[0_6px_18px_rgb(0_0_0/0.22)] transition-transform duration-150 focus-visible:ring-2 focus-visible:ring-offset-2 focus-visible:outline-hidden enabled:active:scale-95 disabled:opacity-50 md:enabled:hover:scale-105"
      aria-label="Play"
      title="Play"
      disabled={!canPlay}
      onclick={onplay}
    >
      <Play class="size-6 translate-x-px" fill="currentColor" />
    </button>
    <ShuffleToggle scope={shuffleScope} appearance="icon" />
  {/if}

  {#if page}
    <Button
      variant="bordered"
      class="hover:border-foreground text-subheadline relative rounded-full px-4 font-semibold after:absolute after:inset-x-0 after:-inset-y-1.5 after:content-[''] md:text-sm"
      busy={page.followBusy}
      disabled={!canFollow}
      title={canFollow ? undefined : 'Waiting for the catalog to confirm who this is'}
      onclick={() => void page.toggleFollow()}
    >
      <!-- As wide as "Following" either way, the spinner over the label rather than beside it, so
           the button never grows under the finger and the menu beside it never moves. -->
      <StableLabel
        labels={FOLLOW_LABELS}
        current={follow ? 'Following' : 'Follow'}
        class={page.followBusy ? 'opacity-0' : undefined}
      />
      {#if page.followBusy}<Spinner class="absolute inset-0 m-auto size-3.5" />{/if}
    </Button>

    {#if follow}
      <LazyDropdownMenu>
        {#snippet trigger({ props })}
          <Button
            {...props}
            variant="ghost"
            size="icon-lg"
            class="size-11 rounded-full"
            aria-label="Follow settings"
          >
            <Ellipsis class="size-6" />
          </Button>
        {/snippet}
        {#snippet content(DropdownMenu)}
          <DropdownMenu.Content align="start" class="w-64">
            <DropdownMenu.Label>
              New releases
              <span class="text-muted-foreground block text-xs font-normal">
                {followSummary(follow.releaseKinds, follow.autoDownload)}
              </span>
            </DropdownMenu.Label>
            {#each ALL_KINDS as kind (kind)}
              <DropdownMenu.CheckboxItem
                bind:checked={() => follow.releaseKinds.includes(kind), (v) => toggleKind(kind, v)}
                disabled={
                  page.followSaving ||
                  (follow.releaseKinds.length === 1 && follow.releaseKinds[0] === kind)
                }
                closeOnSelect={false}
              >
                {KIND_PLURAL[kind]}
              </DropdownMenu.CheckboxItem>
            {/each}
            <DropdownMenu.Separator />
            <DropdownMenu.CheckboxItem
              bind:checked={
                () => follow.autoDownload, (v) => void page.updateFollow({ autoDownload: v })
              }
              disabled={page.followSaving}
              closeOnSelect={false}
            >
              <span class="flex flex-col">
                <span>Download automatically</span>
                <span class="text-muted-foreground text-xs">Off: only tell me about them</span>
              </span>
            </DropdownMenu.CheckboxItem>
            <DropdownMenu.Separator />
            <DropdownMenu.Item>
              {#snippet child({ props })}
                <a {...props} href="/following">All followed artists</a>
              {/snippet}
            </DropdownMenu.Item>
            <DropdownMenu.Item variant="destructive" onclick={() => void page.toggleFollow()}>
              Unfollow
            </DropdownMenu.Item>
          </DropdownMenu.Content>
        {/snippet}
      </LazyDropdownMenu>
    {/if}
  {/if}
</div>

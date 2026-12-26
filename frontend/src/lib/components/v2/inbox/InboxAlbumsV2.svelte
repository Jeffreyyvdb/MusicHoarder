<script lang="ts">
  import { page } from '$app/state';
  import { isAdmin } from '#lib/auth/capabilities.ts';
  import { Loader2, Disc3, Wand2 } from '@lucide/svelte';
  import {
    fetchSplitAlbums,
    healSplitAlbums,
    fetchAlbumDuplicates,
    mergeAlbums,
    dismissAlbumDuplicates,
    type AlbumSplitGroup,
    type AlbumDuplicatePair
  } from '#lib/api-client.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { toast } from 'svelte-sonner';
  import InboxDedupQueueShell from './InboxDedupQueueShell.svelte';
  import { DedupQueueController } from './dedup-queue.svelte';
  import { snapshotDedupKeys, toastWithUndo } from './dedup-undo';

  type Props = { oncount?: (n: number | null) => void };
  const { oncount }: Props = $props();

  let splits = $state<AlbumSplitGroup[]>([]);
  let pairs = $state<AlbumDuplicatePair[]>([]);
  let healSummary = $state<string | null>(null);

  const total = $derived(splits.length + pairs.length);
  const HEAL_KEY = 'heal';

  const controller = new DedupQueueController({
    fetch: async () => {
      // The split-album dry run spans every account's library, so it is the admin's alone; the
      // demo account gets the near-duplicate titles, which are its own.
      const [splitRes, pairRes] = await Promise.all([
        isAdmin(page.data.user) ? fetchSplitAlbums() : { groups: [] },
        fetchAlbumDuplicates()
      ]);
      return () => {
        splits = splitRes.groups ?? [];
        pairs = pairRes.pairs ?? [];
      };
    },
    total: () => total,
    oncount: (n) => oncount?.(n),
    loadErrorMessage: 'Failed to load album duplicates',
    reloadErrorMessage: 'Failed to reload albums'
  });

  // A heal re-tags every split album library-wide and has no Undo (heals converge on their own,
  // so the log marks them not revertible), so it asks first.
  let confirmHeal = $state(false);
  let healingFromDialog = false;
  const splitTrackTotal = $derived(splits.reduce((n, g) => n + g.membersNeedingCorrection, 0));

  function healAll() {
    return controller.run(
      HEAL_KEY,
      async () => {
        const res = await healSplitAlbums();
        healSummary = `Healed ${res.groupsHealed} group${res.groupsHealed === 1 ? '' : 's'} — ${res.songsCorrected} tracks corrected, ${res.songsRequeued} re-queued for re-tag.`;
        // Heals converge on their own and are not revertible, so no Undo here.
        toast.success(healSummary);
      },
      { force: true, index: 0 }
    );
  }

  function artistOf(p: AlbumDuplicatePair): string {
    return p.artistDisplay || p.artistKey;
  }

  function keepAlbum(p: AlbumDuplicatePair, keep: string, merge: string) {
    return controller.run(pairKey(p), async () => {
      const before = await snapshotDedupKeys();
      await mergeAlbums(artistOf(p), keep, merge);
      await toastWithUndo(`Kept “${keep}”`, 'album-merge', before, () => controller.reloadAll());
    });
  }

  function notSame(p: AlbumDuplicatePair) {
    return controller.run(pairKey(p), async () => {
      await dismissAlbumDuplicates(artistOf(p), p.albumA, p.albumB);
      toast.success('Marked as different albums');
    });
  }

  function pairKey(p: AlbumDuplicatePair): string {
    return `${p.artistKey}|${p.albumA}|${p.albumB}`;
  }

  const meta = $derived(
    controller.loading || controller.error
      ? null
      : `${splits.length} split album${splits.length === 1 ? '' : 's'} · ${pairs.length} near-duplicate pair${pairs.length === 1 ? '' : 's'}`
  );
</script>

{#snippet actionLabel(key: string, text: string, primary = false)}
  <span
    class="text-body flex min-w-0 items-center gap-2 md:text-sm {primary
      ? 'text-primary'
      : 'text-foreground'}"
  >
    {#if controller.actingKey === key}<Loader2 class="size-4 shrink-0 animate-spin" />{/if}
    <span class="min-w-0 break-words">{text}</span>
  </span>
{/snippet}

<!-- A single-level list of decision cards at every width (no push), like Artist names. -->
<InboxDedupQueueShell
  {controller}
  title="Album names"
  {meta}
  refreshLabel="Refresh album issues"
  loadingLabel="Scanning albums…"
  emptyTitle="No album issues found"
>
  {#snippet emptyBody()}
    Split albums (tracks disagreeing on identity) and near-duplicate titles ("The Blueprint 3" vs
    "Blueprint 3") show up here with one-step fixes.
    {#if healSummary}<span class="mt-2 block">{healSummary}</span>{/if}
  {/snippet}

  {#snippet children(cardError)}
    {#if splits.length > 0}
      <GroupedList.Section
        header="{splits.length} album{splits.length === 1
          ? ' is'
          : 's are'} split across identities"
        data-queue-item={HEAL_KEY}
      >
        {#each splits as g (`${g.artistKey}|${g.albumKey}`)}
          <GroupedList.Row
            icon={Disc3}
            label={g.electedIdentity.album ?? g.albumKey}
            sublabel="{g.electedIdentity.albumArtist ??
              g.artistKey} · {g.memberCount} tracks, {g.membersNeedingCorrection} need correction{g
              .distinctFolders.length > 1
              ? ` · ${g.distinctFolders.length} destination folders`
              : ''}"
          />
        {/each}
        <!-- An action row: the tint is on the label, the way a UITableView action row is
             drawn; a filled tile would read as a status. -->
        <GroupedList.Row
          busy={controller.actingKey != null}
          data-queue-focus="heal"
          onclick={() => (confirmHeal = true)}
        >
          <span class="text-body text-primary flex min-w-0 items-center gap-2 md:text-sm">
            {#if controller.actingKey === HEAL_KEY}<Loader2
                class="size-4 shrink-0 animate-spin"
              />{:else}<Wand2 class="size-4 shrink-0" aria-hidden="true" />{/if}
            Heal all
          </span>
        </GroupedList.Row>
        {#snippet footer()}
          Tracks of one album carrying different release/year/artist tags. One heal pass elects a
          single identity per album and re-tags built files in place.
          {#if healSummary}<span class="mt-1 block">{healSummary}</span>{/if}
          {@render cardError(HEAL_KEY)}
        {/snippet}
      </GroupedList.Section>
    {/if}

    {#each pairs as p (pairKey(p))}
      {@const key = pairKey(p)}
      <GroupedList.Section
        header="{artistOf(p)} · {p.evidence}{p.fuzzyRatio != null
          ? ` · ${Math.round(p.fuzzyRatio)}%`
          : ''}"
        data-queue-item={key}
      >
        <GroupedList.Row
          busy={controller.actingKey != null}
          data-queue-focus="keep-a"
          value="{p.songCountA} track{p.songCountA === 1 ? '' : 's'}"
          onclick={() => keepAlbum(p, p.albumA, p.albumB)}
        >
          {@render actionLabel(key, `Keep “${p.albumA}”`, true)}
        </GroupedList.Row>
        <GroupedList.Row
          busy={controller.actingKey != null}
          data-queue-focus="keep-b"
          value="{p.songCountB} track{p.songCountB === 1 ? '' : 's'}"
          onclick={() => keepAlbum(p, p.albumB, p.albumA)}
        >
          {@render actionLabel(key, `Keep “${p.albumB}”`, true)}
        </GroupedList.Row>
        <GroupedList.Row
          label="Not the same album"
          busy={controller.actingKey != null}
          data-queue-focus="not-same"
          onclick={() => notSame(p)}
        />
        {#snippet footer()}
          Keeping one title moves the other album’s tracks onto it and re-tags built files in place.
          {@render cardError(key)}
        {/snippet}
      </GroupedList.Section>
    {/each}
  {/snippet}
</InboxDedupQueueShell>

<AlertDialog.Root bind:open={confirmHeal}>
  <AlertDialog.Content
    onCloseAutoFocus={(e) => {
      if (!healingFromDialog) return;
      healingFromDialog = false;
      e.preventDefault();
    }}
  >
    <AlertDialog.Header>
      <AlertDialog.Title>
        Heal {splits.length} split album{splits.length === 1 ? '' : 's'}?
      </AlertDialog.Title>
      <AlertDialog.Description>
        Each album gets one identity, and {splitTrackTotal.toLocaleString()}
        {splitTrackTotal === 1 ? 'track is' : 'tracks are'} re-tagged to match it, built files in place.
        A heal can’t be reverted from Recent cleanup actions.
      </AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action
        onclick={() => {
          healingFromDialog = true;
          confirmHeal = false;
          void healAll();
        }}
      >
        Heal all
      </AlertDialog.Action>
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

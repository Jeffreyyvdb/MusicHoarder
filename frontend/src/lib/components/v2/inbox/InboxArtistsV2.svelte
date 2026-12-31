<script lang="ts">
  import { Check, Loader2, Merge, Split } from '@lucide/svelte';
  import {
    fetchArtistDuplicates,
    mergeArtists,
    splitArtistCredit,
    dismissArtistDuplicates,
    type ArtistDuplicateReport,
    type ArtistDuplicateCluster,
    type CombinedCreditCandidate
  } from '#lib/api-client.ts';
  import { Badge } from '#lib/components/ui/badge/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { toast } from 'svelte-sonner';
  import { cn } from '#lib/utils.ts';
  import InboxDedupQueueShell from './InboxDedupQueueShell.svelte';
  import { DedupQueueController } from './dedup-queue.svelte';
  import { snapshotDedupKeys, toastWithUndo } from './dedup-undo';
  import { radioGroup, radioTabIndex } from '#lib/components/review/radio-group.ts';

  type Props = { oncount?: (n: number | null) => void };
  const { oncount }: Props = $props();

  let report = $state<ArtistDuplicateReport | null>(null);
  // Per-cluster canonical pick, keyed by the cluster's suggested canonical (stable per load).
  let canonicalPick = $state<Record<string, string>>({});

  const total = $derived((report?.clusters.length ?? 0) + (report?.combinedCredits.length ?? 0));

  const controller = new DedupQueueController({
    fetch: async () => {
      const next = await fetchArtistDuplicates();
      return () => {
        report = next;
        canonicalPick = {};
      };
    },
    total: () => total,
    oncount: (n) => oncount?.(n),
    loadErrorMessage: 'Failed to load artist duplicates',
    reloadErrorMessage: 'Failed to reload artists'
  });

  function pickedCanonical(cluster: ArtistDuplicateCluster): string {
    return canonicalPick[cluster.suggestedCanonical] ?? cluster.suggestedCanonical;
  }

  function merge(cluster: ArtistDuplicateCluster) {
    const canonical = pickedCanonical(cluster);
    const variants = cluster.variants.map((v) => v.name).filter((n) => n !== canonical);
    return controller.run(cluster.suggestedCanonical, async () => {
      const before = await snapshotDedupKeys();
      await mergeArtists(canonical, variants);
      await toastWithUndo(`Merged into “${canonical}”`, 'artist-merge', before, () =>
        controller.reloadAll()
      );
    });
  }

  function dismiss(cluster: ArtistDuplicateCluster) {
    return controller.run(cluster.suggestedCanonical, async () => {
      await dismissArtistDuplicates(cluster.variants.map((v) => v.name));
      toast.success('Marked as different artists');
    });
  }

  function split(credit: string) {
    return controller.run(`credit:${credit}`, async () => {
      const before = await snapshotDedupKeys();
      await splitArtistCredit(credit);
      await toastWithUndo(`Split “${credit}”`, 'artist-credit-split', before, () =>
        controller.reloadAll()
      );
    });
  }

  const partList = new Intl.ListFormat('en', { type: 'conjunction' });

  // What Split does, said on the row: the artists it lists separately, and — where the credit is
  // the album artist — that those tracks are filed under the lead instead of a folder of their own.
  function creditSummary(credit: CombinedCreditCandidate): string {
    const tracks = `${credit.songCount} track${credit.songCount === 1 ? '' : 's'}`;
    const moved = credit.albumArtistSongCount ?? 0;
    const filing =
      moved === 0
        ? ''
        : `, files ${moved === credit.songCount ? '' : `${moved} `}under ${credit.parts[0]}`;
    return `Splits into ${partList.format(credit.parts)}${filing} — ${tracks}`;
  }

  function clusterHeader(cluster: ArtistDuplicateCluster): string {
    const tracks = cluster.variants.reduce((s, v) => s + v.songCount, 0);
    return `${cluster.suggestedCanonical} · ${cluster.variants.length} spellings · ${tracks} track${tracks === 1 ? '' : 's'}`;
  }

  const meta = $derived(
    report && !controller.loading
      ? `${report.clusters.length} spelling cluster${report.clusters.length === 1 ? '' : 's'} · ${
          report.combinedCredits.length
        } combined credit${report.combinedCredits.length === 1 ? '' : 's'}`
      : controller.loading
        ? null
        : undefined
  );
</script>

<!-- A single-level list of decision cards at every width (no push): each card holds its own
     choice and its actions, so there is nothing for a detail page to add. -->
<InboxDedupQueueShell
  {controller}
  title="Artist names"
  {meta}
  refreshLabel="Refresh artist duplicates"
  loadingLabel="Scanning artists…"
  emptyTitle="No artist duplicates found"
>
  {#snippet emptyBody()}
    Variant spellings of one artist ("JAY-Z" / "JAYZ") and combined credits registered as a single
    artist ("A &amp; B", "Hef met Jayh") show up here with a one-step fix.
  {/snippet}

  {#snippet children(cardError)}
    {#if report}
      {#each report.clusters as cluster (cluster.suggestedCanonical)}
        {@const canonical = pickedCanonical(cluster)}
        {@const busy = controller.actingKey === cluster.suggestedCanonical}
        <GroupedList.Section
          header={clusterHeader(cluster)}
          data-queue-item={cluster.suggestedCanonical}
        >
          <!-- Pick the spelling to keep: a single-choice list, the choice a trailing check — a
               radio group (one Tab stop, arrows move and pick, "2 of 3, checked"), as the
               native radios it replaced were. The last spelling keeps its hairline: the Merge
               row follows it in the same card. -->
          {@const chosenIndex = cluster.variants.findIndex((v) => v.name === canonical)}
          <div
            role="radiogroup"
            aria-label="Spelling to keep for {cluster.suggestedCanonical}"
            use:radioGroup
            class="[&>[data-slot=grouped-list-row]:last-child]:after:block"
          >
            {#each cluster.variants as variant, vi (variant.name)}
              {@const chosen = canonical === variant.name}
              <GroupedList.Row
                onclick={() =>
                  (canonicalPick = {
                    ...canonicalPick,
                    [cluster.suggestedCanonical]: variant.name
                  })
                }
                role="radio"
                aria-checked={chosen}
                tabindex={radioTabIndex(vi, chosenIndex)}
                busy={controller.actingKey != null}
              >
                <span class={cn('text-body md:text-sm', chosen && 'font-semibold')}>
                  {variant.name}
                </span>
                <span class="text-footnote text-muted-foreground tabular-nums md:text-xs">
                  {variant.songCount} track{variant.songCount === 1 ? '' : 's'}
                </span>
                {#snippet trailing()}
                  <span class="flex items-center gap-2">
                    {#if variant.musicBrainzIds.length > 0}
                      <!-- The abbreviation is for the eye; assistive tech gets the words, and the
                         footer spells it out. Grey, not tinted: it is a fact about the spelling,
                         not something to tap. -->
                      <Badge variant="secondary" glass={false}>
                        <span aria-hidden="true">MBID</span><span class="sr-only">
                          Has a MusicBrainz ID
                        </span>
                      </Badge>
                    {/if}
                    <Check
                      class={cn('text-primary size-5 md:size-4', !chosen && 'invisible')}
                      strokeWidth={2.5}
                      aria-hidden="true"
                    />
                  </span>
                {/snippet}
              </GroupedList.Row>
            {/each}
          </div>
          <GroupedList.Row
            busy={controller.actingKey != null}
            data-queue-focus="merge"
            onclick={() => merge(cluster)}
          >
            <span class="text-body text-primary flex min-w-0 items-center gap-2 md:text-sm">
              {#if busy}
                <Loader2 class="size-4 shrink-0 animate-spin" />
              {:else}
                <Merge class="size-4 shrink-0" aria-hidden="true" />
              {/if}
              <span class="min-w-0 break-words">Merge into “{canonical}”</span>
            </span>
          </GroupedList.Row>
          <GroupedList.Row
            label="Not the same"
            busy={controller.actingKey != null}
            data-queue-focus="dismiss"
            onclick={() => dismiss(cluster)}
          />
          {#snippet footer()}
            {#if cluster.evidence.length > 0}
              <p>{cluster.evidence.join(' · ')}</p>
            {/if}
            <p class={cn(cluster.evidence.length > 0 && 'mt-1')}>
              Merging rewrites the artist tags on every affected track and re-tags built files in
              place.
              {#if cluster.variants.some((v) => v.musicBrainzIds.length > 0)}
                MBID marks a spelling that has a MusicBrainz ID.
              {/if}
            </p>
            {@render cardError(cluster.suggestedCanonical)}
          {/snippet}
        </GroupedList.Section>
      {/each}

      {#if report.combinedCredits.length > 0}
        <GroupedList.Section
          header="Combined credits registered as one artist"
          footer="Splitting lists each artist on the track separately. Where the credit is also the album artist, the tracks are filed under the first artist instead. Built files are re-tagged, and moved when their folder changes."
        >
          {#each report.combinedCredits as credit (credit.credit)}
            {@const key = `credit:${credit.credit}`}
            <GroupedList.Row
              label={credit.credit}
              sublabel={creditSummary(credit)}
              data-queue-item={key}
            >
              {@render cardError(key)}
              {#snippet trailing()}
                <Button
                  variant="outline"
                  size="sm"
                  class="h-11 gap-1.5 rounded-full px-4 text-[0.9375rem] md:h-7 md:rounded-lg md:px-2.5 md:text-[0.75rem]"
                  busy={controller.actingKey != null}
                  data-queue-focus="split"
                  onclick={() => split(credit.credit)}
                >
                  {#if controller.actingKey === key}
                    <Loader2 class="size-4 animate-spin md:size-3.5" />
                  {:else}
                    <Split class="size-4 md:size-3.5" aria-hidden="true" />
                  {/if}
                  Split credit
                </Button>
              {/snippet}
            </GroupedList.Row>
          {/each}
        </GroupedList.Section>
      {/if}
    {/if}
  {/snippet}
</InboxDedupQueueShell>

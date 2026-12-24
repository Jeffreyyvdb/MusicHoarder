<script lang="ts">
  import { untrack } from 'svelte';
  import { AlertTriangle, Loader2 } from '@lucide/svelte';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import type { StorageRoot } from '#lib/api-client.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import { storageUsage } from '#lib/stores/storage-usage.svelte.ts';
  import {
    categoryMeta,
    libraryVolume,
    originMeta,
    rootLabel,
    volumeLabel,
    volumeUsage
  } from '#lib/storage-usage-meta.ts';
  import { formatBytesShort, formatFileSize, formatRelativeTime } from '#lib/formatters.ts';
  import { offersMusicSources } from '#lib/native/ios-limits.ts';

  // A bottom sheet on a phone (grabber, drag to dismiss) and a centred dialog on a desktop — the
  // BottomSheet primitive switches at md. One scroller: the sheet body, never a second one
  // nested inside it. Opened from the sidebar footer, the Manage hub and the account panel; the
  // shell mounts it, so it outlives whichever of those opened it.

  // Re-read on every open, so the sheet never shows a figure older than the sidebar's.
  $effect(() => {
    if (storageUsage.dialogOpen) untrack(() => void storageUsage.reload());
  });

  const snap = $derived(storageUsage.snapshot);
  const computing = $derived(storageUsage.computing);
  const error = $derived(storageUsage.error);

  let wasComputing = false;
  let lastAnnouncedError: string | null = null;
  let announcedEmpty = false;
  $effect(() => {
    if (!storageUsage.dialogOpen) {
      wasComputing = false;
      lastAnnouncedError = null;
      announcedEmpty = false;
      return;
    }
    if (computing && !wasComputing) {
      liveAnnouncer.announce(snap ? 'Measuring storage…' : 'Measuring your folders…', {
        politeness: 'polite',
        channel: 'storage-breakdown-status'
      });
    }
    wasComputing = computing;

    const errorMessage = error ? (snap ? 'Storage refresh failed.' : error) : null;
    if (errorMessage && errorMessage !== lastAnnouncedError) {
      liveAnnouncer.announce(errorMessage, {
        politeness: 'assertive',
        channel: 'storage-breakdown-error'
      });
    }
    lastAnnouncedError = errorMessage;

    if (!snap && !computing && !error) {
      if (!announcedEmpty) {
        liveAnnouncer.announce('No measurement yet.', {
          politeness: 'polite',
          channel: 'storage-breakdown-empty'
        });
        announcedEmpty = true;
      }
    } else {
      announcedEmpty = false;
    }
  });

  // The library's volume first: how full that one is decides whether more music fits.
  const volumes = $derived.by(() => {
    if (!snap) return [];
    const library = libraryVolume(snap);
    return library ? [library, ...snap.volumes.filter((v) => v !== library)] : snap.volumes;
  });
  const categories = $derived((snap?.categories ?? []).filter((c) => c.bytes > 0));
  const libraryBytes = $derived(snap?.categories.find((c) => c.key === 'library')?.bytes ?? 0);
  const origins = $derived(
    (snap?.origins ?? []).filter((o) => o.bytes > 0).sort((a, b) => b.bytes - a.bytes)
  );
  const maxOriginBytes = $derived(Math.max(1, ...origins.map((o) => o.bytes)));
  const untrackedRoots = $derived((snap?.roots ?? []).filter((r) => r.untrackedAudioBytes > 0));
  const unmeasuredRoots = $derived((snap?.roots ?? []).filter((r) => !r.walked));

  function pct(bytes: number, total: number): number {
    return total > 0 ? (bytes / total) * 100 : 0;
  }
  function pctLabel(bytes: number, total: number): string {
    const p = pct(bytes, total);
    if (p >= 10) return `${p.toFixed(0)}%`;
    if (p >= 1) return `${p.toFixed(1)}%`;
    return '<1%';
  }
  function plural(n: number, one: string, many: string): string {
    return `${n.toLocaleString()} ${n === 1 ? one : many}`;
  }
  function fmtDuration(ms: number): string {
    if (ms < 1000) return `${ms} ms`;
    const s = ms / 1000;
    return s < 60 ? `${s.toFixed(s < 10 ? 1 : 0)} s` : `${Math.round(s / 60)} min`;
  }
  function sentence(text: string): string {
    return text.charAt(0).toUpperCase() + text.slice(1);
  }
  function whyNotMeasured(root: StorageRoot): string {
    if (root.skipped === 'offline') return 'the folder is offline';
    if (root.skipped === 'error') return 'the walk failed part-way';
    if (root.skipped?.startsWith('same as')) return `it is ${root.skipped}`;
    if (!root.exists) return 'the folder was not found';
    return root.skipped ?? 'it was skipped';
  }

  function close() {
    storageUsage.dialogOpen = false;
  }
</script>

{#snippet swatch(color: string)}
  <span class="size-2.5 shrink-0 rounded-full {color}" aria-hidden="true"></span>
{/snippet}

<BottomSheet.Root
  open={storageUsage.dialogOpen}
  onOpenChange={(value) => (storageUsage.dialogOpen = value)}
  title="Storage"
  description="What MusicHoarder's files take up on disk, measured folder by folder."
>
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={close}>Done</BottomSheet.Action>
  {/snippet}

  {#if !snap && computing}
    <div
      role="status"
      aria-live="off"
      class="text-muted-foreground flex flex-col items-center justify-center gap-2 px-8 py-12 text-center"
    >
      <Loader2 class="size-5 animate-spin" aria-hidden="true" />
      <span class="text-callout md:text-sm">Measuring your folders…</span>
      <span class="text-footnote max-w-xs md:text-xs">
        The first measurement walks every managed folder. A large library takes a few minutes.
      </span>
    </div>
  {:else if !snap}
    <div class="text-muted-foreground flex flex-col items-center gap-4 px-8 py-12 text-center">
      {#if error}
        <span role="alert" aria-live="off" class="text-callout flex items-center gap-2 md:text-sm">
          <AlertTriangle class="text-warning-text size-4 shrink-0" aria-hidden="true" />
          {error}
        </span>
      {:else}
        <span role="status" aria-live="off" class="text-callout flex items-center gap-2 md:text-sm">
          <AlertTriangle class="text-warning-text size-4 shrink-0" aria-hidden="true" />
          No measurement yet.
        </span>
      {/if}
      <Button
        variant="gray"
        size="pill"
        class="text-primary"
        onclick={() => storageUsage.refresh()}
      >
        Measure now
      </Button>
    </div>
  {:else}
    <div class="flex flex-col gap-7 pt-2">
      {#if volumes.length > 0}
        <GroupedList.Section
          header="Drives"
          footer="Used space includes files MusicHoarder does not manage."
        >
          {#each volumes as v (v.samplePath)}
            {@const usage = volumeUsage(v)}
            <GroupedList.Row>
              <span class="flex flex-wrap items-baseline justify-between gap-x-3">
                <span class="text-body md:text-sm">{volumeLabel(snap, v)}</span>
                <span
                  class="text-subheadline tabular-nums md:text-sm {usage.nearlyFull
                    ? 'text-warning-text font-semibold'
                    : 'text-muted-foreground'}"
                >
                  {usage.pct.toFixed(0)}% full
                </span>
              </span>
              <span
                class="bg-muted border-control-border mt-1.5 block h-3 w-full overflow-hidden rounded-full border"
                aria-hidden="true"
              >
                <span
                  class="block h-full {usage.nearlyFull ? 'bg-warning' : 'bg-chart-1'}"
                  style="width: {usage.pct}%"
                ></span>
              </span>
              <span class="text-footnote text-muted-foreground mt-1 tabular-nums md:text-xs">
                {formatBytesShort(v.freeBytes)} free · {formatBytesShort(usage.usedBytes)} of {formatBytesShort(
                  v.totalBytes
                )} used
              </span>
              <span
                class="text-footnote text-muted-foreground truncate font-mono md:text-xs"
                title={v.samplePath}
              >
                {v.samplePath}
              </span>
            </GroupedList.Row>
          {/each}
        </GroupedList.Section>
      {/if}

      <!-- What we manage, over all drives together, and the bar the rows below explain. -->
      <GroupedList.Section header="MusicHoarder's files" contentClass="px-4 py-3.5">
        <span class="text-title-1 tabular-nums">{formatBytesShort(snap.managedBytes)}</span>
        <div
          class="bg-muted border-control-border mt-3 flex h-3 overflow-hidden rounded-full border"
          role="img"
          aria-label="Storage by type"
        >
          {#each categories as c (c.key)}
            {@const meta = categoryMeta(c.key)}
            <div
              class={meta.color}
              style="width: {pct(c.bytes, snap.managedBytes)}%"
              title="{meta.label}: {formatFileSize(c.bytes)}"
            ></div>
          {/each}
        </div>
      </GroupedList.Section>

      <GroupedList.Section header="By type">
        {#each categories as c (c.key)}
          {@const meta = categoryMeta(c.key)}
          <GroupedList.Row label={meta.label} sublabel={meta.description}>
            {#snippet leading()}{@render swatch(meta.color)}{/snippet}
            {#snippet trailing()}
              <span class="flex flex-col items-end">
                <span class="text-subheadline tabular-nums md:text-sm">
                  {formatFileSize(c.bytes)}
                </span>
                <span class="text-footnote text-muted-foreground tabular-nums md:text-xs">
                  {plural(c.files, 'file', 'files')} · {pctLabel(c.bytes, snap.managedBytes)}
                </span>
              </span>
            {/snippet}
          </GroupedList.Row>
        {/each}
      </GroupedList.Section>

      <GroupedList.Section
        header="Where the library came from"
        footer={origins.length > 0
          ? `Of the ${formatFileSize(libraryBytes)} in your built library.`
          : undefined}
      >
        {#if origins.length === 0}
          <GroupedList.Row>
            <span class="text-subheadline text-muted-foreground md:text-sm">
              No built tracks measured yet.
            </span>
          </GroupedList.Row>
        {:else}
          {#each origins as o (o.key)}
            {@const meta = originMeta(o.key)}
            <GroupedList.Row label={meta.label}>
              <span
                class="bg-muted border-control-border mt-1.5 mb-0.5 block h-1.5 w-full overflow-hidden rounded-full border"
                aria-hidden="true"
              >
                <span
                  class="block h-full rounded-full {meta.color}"
                  style="width: {pct(o.bytes, maxOriginBytes)}%"
                ></span>
              </span>
              {#snippet trailing()}
                <span class="flex flex-col items-end">
                  <span class="text-subheadline tabular-nums md:text-sm">
                    {formatFileSize(o.bytes)}
                  </span>
                  <span class="text-footnote text-muted-foreground tabular-nums md:text-xs">
                    {plural(o.files, 'track', 'tracks')}
                  </span>
                </span>
              {/snippet}
            </GroupedList.Row>
          {/each}
        {/if}
      </GroupedList.Section>

      <!-- Prose, one note per cell. -->
      <GroupedList.Section
        header="Notes"
        contentClass="text-subheadline text-muted-foreground md:text-sm"
      >
        {#if snap.duplicates.tracks > 0}
          <GroupedList.Row>
            <p>
              <span class="text-foreground tabular-nums">
                {formatFileSize(snap.duplicates.bytes)}
              </span>
              across {plural(snap.duplicates.tracks, 'track', 'tracks')} flagged as duplicates, counting
              every copy on disk.
            </p>
          </GroupedList.Row>
        {/if}
        {#if offersMusicSources() && snap.reclaimable.stagedSourceBytes > 0}
          <GroupedList.Row>
            <p>
              <span class="text-foreground tabular-nums">
                {formatFileSize(snap.reclaimable.stagedSourceBytes)}
              </span>
              of staged downloads can be released now that their library copies are verified —
              <a href="/settings?tab=sources" onclick={close} class="mh-inline-link">
                release them in Settings
              </a>.
            </p>
          </GroupedList.Row>
        {/if}
        {#each untrackedRoots as r (r.key)}
          <GroupedList.Row>
            <p>
              <span class="text-foreground tabular-nums">
                {formatFileSize(r.untrackedAudioBytes)}
              </span>
              of audio in {rootLabel(r.key)} ({plural(r.untrackedAudioFiles, 'file', 'files')}) is
              not tracked by any library track.
            </p>
          </GroupedList.Row>
        {/each}
        {#each unmeasuredRoots as r (r.key)}
          <GroupedList.Row>
            <p>
              {sentence(rootLabel(r.key))}
              <span class="font-mono text-[0.9em] break-all">{r.path}</span> was not measured: {whyNotMeasured(
                r
              )}.
            </p>
          </GroupedList.Row>
        {/each}
        <GroupedList.Row>
          <p>
            Lyrics live in the database and are embedded in the audio tags — there are no lyric
            files{#if snap.lyrics.tracksWithLyrics > 0}
              (about {formatFileSize(snap.lyrics.approxTextBytes)} of text over {plural(
                snap.lyrics.tracksWithLyrics,
                'track',
                'tracks'
              )}){/if}.
          </p>
        </GroupedList.Row>
        <GroupedList.Row>
          <p>The database itself is not included.</p>
        </GroupedList.Row>
      </GroupedList.Section>

      <GroupedList.Section>
        {#snippet footer()}
          Measured {formatRelativeTime(snap.computedAtUtc)} · took {fmtDuration(
            snap.durationMs
          )}{#if error}
            · <span class="text-warning-text">last refresh failed</span>{/if}
        {/snippet}
        <GroupedList.Row onclick={() => storageUsage.refresh()} disabled={computing}>
          <span class="text-body text-primary flex items-center gap-2 md:text-sm">
            {#if computing}
              <Loader2 class="size-4 animate-spin" aria-hidden="true" /> Measuring…
            {:else}
              Measure again
            {/if}
          </span>
        </GroupedList.Row>
      </GroupedList.Section>
    </div>
  {/if}
</BottomSheet.Root>

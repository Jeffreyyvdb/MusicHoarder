<script lang="ts" module>
  export { REPORT_REASONS, reportReasonLabel } from '#lib/report-reasons.ts';
</script>

<script lang="ts">
  import { Check, Loader2 } from '@lucide/svelte';
  import { mediaAppearance } from '#lib/hardware/hardware-mode.svelte.ts';
  import { toast } from 'svelte-sonner';
  import * as BottomSheet from '#lib/components/ui/bottom-sheet/index.ts';
  import * as GroupedList from '#lib/components/ui/grouped-list/index.ts';
  import { radioGroup, radioTabIndex } from '#lib/components/review/radio-group.ts';
  import { reportSong, type SongReportReason } from '#lib/api-client.ts';
  import { REPORT_REASONS } from '#lib/report-reasons.ts';
  import { page } from '$app/state';
  import { canRequestMusic, isAdmin } from '#lib/auth/capabilities.ts';
  import { afterSongRemoved } from '#lib/library/after-song-removed.ts';

  // "Report wrong download": says what was wrong with a track MusicHoarder downloaded, and what should
  // happen to it. An admin's removal deletes the files; a member's only takes the song out of their
  // library, since other libraries may play the same file. The report is kept on Manage → Reported
  // downloads, with what was asked for and where the audio came from, to learn from.
  type Props = {
    open?: boolean;
    songId: number;
    /** The track's title, for the sheet's subtitle and the toast. */
    label: string;
    /** Opened from inside Now Playing: stacks above it (z-70) in its dark media appearance. */
    nested?: boolean;
  };

  let { open = $bindable(false), songId, label, nested = false }: Props = $props();

  let reason = $state<SongReportReason | null>(null);
  let note = $state('');
  type Outcome = 'replace' | 'remove' | 'keep';
  let outcome = $state<Outcome>('remove');
  let busy = $state(false);
  const selectedIndex = $derived(REPORT_REASONS.findIndex((option) => option.id === reason));
  const admin = $derived(isAdmin(page.data.user));
  const canReplace = $derived(canRequestMusic(page.data.user));
  const outcomes = $derived<{ id: Outcome; label: string; sublabel: string }[]>([
    ...(canReplace
      ? [
          {
            id: 'replace' as const,
            label: 'Get another one',
            sublabel: 'Removes this one and requests the song from another source'
          }
        ]
      : []),
    {
      id: 'remove',
      label: 'Remove it',
      sublabel: admin
        ? 'Deletes the downloaded file and its library copy'
        : 'Takes the song out of your library'
    },
    { id: 'keep', label: 'Keep it', sublabel: 'Only records the report' }
  ]);
  const outcomeIndex = $derived(outcomes.findIndex((option) => option.id === outcome));
  const noteHintId = $props.id();

  $effect(() => {
    if (open) {
      reason = null;
      note = '';
      outcome = canReplace && !admin ? 'replace' : 'remove';
      busy = false;
    }
  });

  async function submit() {
    if (!reason || busy) return;
    busy = true;
    try {
      const replace = outcome === 'replace';
      const remove = outcome !== 'keep';
      await reportSong(songId, { reason, note: note.trim() || null, remove, replace });
      open = false;
      if (remove) {
        toast.success(replace ? `Looking for another ${label}` : `Removed ${label}`, {
          description: replace
            ? 'It appears in your library when it is found. Follow it in your wishlist.'
            : 'Reported as a wrong download and removed from your library.'
        });
        afterSongRemoved(songId);
      } else {
        toast.success('Reported', { description: `${label} stays in your library.` });
      }
    } catch (err) {
      toast.error('Could not report the track', {
        description: err instanceof Error ? err.message : undefined
      });
    } finally {
      busy = false;
    }
  }
</script>

<BottomSheet.Root
  bind:open
  {nested}
  class={nested ? mediaAppearance() : undefined}
  title="Report Download"
  description={label}
>
  {#snippet leading()}
    <BottomSheet.Action onclick={() => (open = false)}>Cancel</BottomSheet.Action>
  {/snippet}
  {#snippet trailing()}
    <BottomSheet.Action prominent onclick={submit} disabled={!reason || busy}>
      {#if busy}<Loader2 class="size-4 animate-spin" />{/if}
      {{ replace: 'Replace', remove: 'Remove', keep: 'Report' }[outcome]}
    </BottomSheet.Action>
  {/snippet}

  <div class="flex flex-col gap-7 pt-1 pb-2">
    <GroupedList.Section header="What's wrong?">
      <div role="radiogroup" aria-label="What's wrong?" use:radioGroup>
        {#each REPORT_REASONS as option, index (option.id)}
          <GroupedList.Row
            role="radio"
            aria-checked={reason === option.id}
            tabindex={radioTabIndex(index, selectedIndex)}
            disabled={busy}
            label={option.label}
            sublabel={option.sublabel}
            onclick={() => (reason = option.id)}
          >
            {#snippet trailing()}
              {#if reason === option.id}
                <Check class="text-primary size-5" strokeWidth={2.5} aria-hidden="true" />
              {/if}
            {/snippet}
          </GroupedList.Row>
        {/each}
      </div>
    </GroupedList.Section>

    <GroupedList.Section
      header="Note"
      footer="Optional — what you expected, or what you got instead."
      footerId={noteHintId}
    >
      <GroupedList.Row>
        <textarea
          bind:value={note}
          maxlength={1000}
          rows={2}
          autocapitalize="sentences"
          aria-label="Note"
          aria-describedby={noteHintId}
          placeholder="It's the live version from 2019"
          class="placeholder:text-muted-foreground text-body field-sizing-content min-h-12 w-full min-w-0 resize-none bg-transparent py-2.5 focus-visible:outline-hidden md:py-1.5 md:text-sm"
        ></textarea>
      </GroupedList.Row>
    </GroupedList.Section>

    <GroupedList.Section
      header="What should happen?"
      footer={outcome === 'remove'
        ? 'Your wishlist keeps the track as failed, so it is not downloaded again unless you retry it.'
        : undefined}
    >
      <div role="radiogroup" aria-label="What should happen?" use:radioGroup>
        {#each outcomes as option, index (option.id)}
          <GroupedList.Row
            role="radio"
            aria-checked={outcome === option.id}
            tabindex={radioTabIndex(index, outcomeIndex)}
            disabled={busy}
            label={option.label}
            sublabel={option.sublabel}
            onclick={() => (outcome = option.id)}
          >
            {#snippet trailing()}
              {#if outcome === option.id}
                <Check class="text-primary size-5" strokeWidth={2.5} aria-hidden="true" />
              {/if}
            {/snippet}
          </GroupedList.Row>
        {/each}
      </div>
    </GroupedList.Section>
  </div>
</BottomSheet.Root>

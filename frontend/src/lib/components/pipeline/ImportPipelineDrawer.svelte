<script lang="ts">
  import { cubicOut } from 'svelte/easing';
  import {
    ScanLine,
    Disc3,
    Sparkles,
    PackageCheck,
    ArrowRight,
    Loader2,
    Square,
    X
  } from '@lucide/svelte';
  import { ScrollArea } from '#lib/components/ui/scroll-area/index.ts';
  import { Button } from '#lib/components/ui/button/index.ts';
  import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
  import {
    pipelineOverlay,
    JOB_CONFIRM_COPY,
    type JobConfirm,
    type StageKey
  } from '#lib/stores/pipeline-overlay.svelte.ts';
  import PipelineStageCard from './PipelineStageCard.svelte';
  import PipelineLogRow from './PipelineLogRow.svelte';
  import { fly } from '#lib/motion.ts';
  import { liveAnnouncer } from '#lib/stores/live-announcer.svelte.ts';
  import {
    pipelineActivityFailureAnnouncement,
    pipelineActivityMilestoneAnnouncement,
    pipelineStateAnnouncement,
    type PipelineCoarseState
  } from '#lib/announcements.ts';

  const headingId = $props.id();

  const snap = $derived(pipelineOverlay.snapshot);
  const overview = $derived(pipelineOverlay.overview);
  const rates = $derived(pipelineOverlay.rates);

  const sourcePath = $derived(overview?.sourcePath ?? '—');
  const destinationPath = $derived(overview?.destinationPath ?? '—');

  const processed = $derived(pipelineOverlay.processed);
  const remaining = $derived(pipelineOverlay.remaining);
  const etaSeconds = $derived(pipelineOverlay.etaSeconds);
  const anyRunning = $derived(pipelineOverlay.isAnyRunning);

  const discovered = $derived(snap?.discovered ?? 0);
  const buildTarget = $derived(overview?.job?.tracksBuildEligible || snap?.enriched || discovered);

  function formatEta(seconds: number | null): string {
    if (seconds == null) return '—';
    const s = Math.max(0, seconds);
    const h = Math.floor(s / 3600);
    const m = Math.floor((s % 3600) / 60);
    const sec = s % 60;
    return [h, m, sec].map((n) => n.toString().padStart(2, '0')).join(':');
  }

  const recent = $derived(overview?.recentActivity ?? []);
  /** Rows of the tail read at full strength; the rest step down a text tier (PipelineLogRow). */
  const LOG_FRESH_ROWS = 8;
  const STAGE_KEYS: readonly StageKey[] = ['scan', 'fingerprint', 'enrich', 'build'];

  const anyFlowing = $derived(
    STAGE_KEYS.some((k) => pipelineOverlay.isStageRunning(k) && !pipelineOverlay.isStagePaused(k))
  );
  const anyPaused = $derived(STAGE_KEYS.some((k) => pipelineOverlay.isStagePaused(k)));
  const coarseState = $derived<PipelineCoarseState>(
    anyFlowing ? 'running' : anyPaused ? 'paused' : 'idle'
  );

  let previousCoarseState: PipelineCoarseState | null = null;
  $effect(() => {
    const next = coarseState;
    const message = pipelineStateAnnouncement(previousCoarseState, next);
    previousCoarseState = next;
    if (message) {
      liveAnnouncer.announce(message, {
        politeness: 'polite',
        channel: 'pipeline-status',
        throttleMs: 1000
      });
    }
  });

  // Route throttled milestone summaries (<= 1 per 5s) and immediate failure notices through
  // liveAnnouncer while keeping the raw DOM log list aria-live="off" to prevent speech flooding.
  let seenActivityIds: Set<string> | null = null;
  $effect(() => {
    const list = recent;
    if (seenActivityIds === null) {
      seenActivityIds = new Set(list.map((a) => a.id));
      return;
    }
    const unseen = list.filter((a) => !seenActivityIds!.has(a.id));
    for (const a of list) seenActivityIds.add(a.id);
    if (unseen.length === 0) return;

    const failures = unseen.filter((a) => a.kind === 'failed');
    const failureMsg = pipelineActivityFailureAnnouncement(failures);
    if (failureMsg) {
      liveAnnouncer.announce(failureMsg, {
        politeness: 'polite',
        channel: 'pipeline-log-error'
      });
      return;
    }

    const milestoneMsg = pipelineActivityMilestoneAnnouncement(unseen);
    if (milestoneMsg) {
      liveAnnouncer.announce(milestoneMsg, {
        politeness: 'polite',
        channel: 'pipeline-log',
        throttleMs: 5000
      });
    }
  });

  // Job control. Feedback is the stage itself changing (Paused badge, pulse stopping); the store
  // toasts only on failure. Confirm state is local so the conveyor page, when it is open under
  // this drawer, never pops a second dialog.
  let confirmOpen = $state(false);
  let confirmKind = $state<JobConfirm>('stop');
  const confirmCopy = $derived(JOB_CONFIRM_COPY[confirmKind]);

  function ask(kind: JobConfirm) {
    confirmKind = kind;
    confirmOpen = true;
  }

  function requestStop() {
    if (pipelineOverlay.needsConfirm('stop')) ask('stop');
    else void pipelineOverlay.cancelRunning();
  }

  function togglePause(key: StageKey) {
    const paused = pipelineOverlay.isStagePaused(key);
    if (!paused && key === 'build' && pipelineOverlay.needsConfirm('pause-build'))
      ask('pause-build');
    else void pipelineOverlay.setStagePaused(key, !paused);
  }

  function confirmAction() {
    // Closed before the request starts rather than after the Action's own close.
    confirmOpen = false;
    if (confirmKind === 'stop') void pipelineOverlay.cancelRunning();
    else void pipelineOverlay.setStagePaused('build', true);
  }
</script>

<aside
  aria-labelledby={headingId}
  class="bg-card border-border shadow-pipeline fixed right-0 bottom-0 left-0 z-40 hidden h-[340px] flex-col border-t md:flex"
  transition:fly={{ y: 40, duration: 250, easing: cubicOut, opacity: 0 }}
>
  <header class="border-border flex items-center justify-between gap-4 border-b px-5 py-3">
    <div class="flex min-w-0 items-center gap-3">
      {#if anyRunning}
        <span
          class="bg-primary ring-primary/25 relative inline-flex size-2.5 shrink-0 rounded-full ring-2"
          aria-hidden="true"
        ></span>
      {/if}
      <div class="min-w-0">
        <div class="flex items-center gap-2">
          <h2 id={headingId} class="text-sm font-semibold">Import pipeline</h2>
          {#if anyRunning}
            <span class="text-primary text-xs font-medium">Running</span>
          {/if}
        </div>
        <div class="text-muted-foreground flex min-w-0 items-center gap-1.5 font-mono text-[11px]">
          <span class="truncate">{sourcePath}</span>
          <ArrowRight class="size-3 shrink-0" />
          <span class="truncate">{destinationPath}</span>
        </div>
      </div>
    </div>

    <!-- Figures are sans with tabular digits (mono is for the paths above); labels are sentence
         case in the secondary text token. -->
    <div class="flex shrink-0 items-center gap-5">
      <div class="hidden text-right md:block">
        <div class="text-muted-foreground text-[11px] font-medium">Processed</div>
        <div class="text-base font-semibold tabular-nums">{processed.toLocaleString()}</div>
      </div>
      <div class="hidden text-right md:block">
        <div class="text-muted-foreground text-[11px] font-medium">Remaining</div>
        <div class="text-base font-semibold tabular-nums">{remaining.toLocaleString()}</div>
      </div>
      <div class="text-right">
        <div class="text-muted-foreground text-[11px] font-medium">Time left</div>
        <div class="text-base font-semibold tabular-nums">{formatEta(etaSeconds)}</div>
      </div>
      {#if pipelineOverlay.canStop}
        <!-- Destructive text on the gray capsule, as the Pipeline page's Stop all row. -->
        <Button
          variant="gray"
          class="text-destructive-text hover:text-destructive-text rounded-full"
          onclick={requestStop}
          disabled={pipelineOverlay.cancelling}
        >
          {#if pipelineOverlay.cancelling}
            <Loader2 class="animate-spin" aria-hidden="true" />
            Stopping…
          {:else}
            <Square class="size-3 fill-current" aria-hidden="true" />
            Stop all
          {/if}
        </Button>
      {/if}
      <Button
        variant="ghost"
        size="icon"
        class="text-muted-foreground rounded-full"
        aria-label="Close import pipeline"
        onclick={() => pipelineOverlay.setOpen(false)}
      >
        <X aria-hidden="true" />
      </Button>
    </div>
  </header>

  <div class="grid min-h-0 flex-1 grid-cols-1 md:grid-cols-[1fr_420px]">
    <ScrollArea class="min-h-0" viewportClass="p-4">
      <div class="grid grid-cols-1 gap-2.5 sm:grid-cols-2 lg:grid-cols-4">
        <PipelineStageCard
          icon={ScanLine}
          label="Scanning"
          status={snap?.scan?.status}
          isPaused={pipelineOverlay.isStagePaused('scan')}
          onTogglePause={() => togglePause('scan')}
          pauseBusy={pipelineOverlay.isStageBusy('scan')}
          count={snap?.scanned ?? 0}
          total={discovered}
          perSec={rates.scan}
        />
        <PipelineStageCard
          icon={Disc3}
          label="Fingerprinting"
          status={snap?.fingerprint?.status}
          isPaused={pipelineOverlay.isStagePaused('fingerprint')}
          onTogglePause={() => togglePause('fingerprint')}
          pauseBusy={pipelineOverlay.isStageBusy('fingerprint')}
          count={snap?.fingerprinted ?? 0}
          total={discovered}
          perSec={rates.fingerprint}
        />
        <PipelineStageCard
          icon={Sparkles}
          label="Enrichment"
          status={snap?.enrich?.status}
          isPaused={pipelineOverlay.isStagePaused('enrich')}
          onTogglePause={() => togglePause('enrich')}
          pauseBusy={pipelineOverlay.isStageBusy('enrich')}
          count={snap?.enriched ?? 0}
          total={discovered}
          perSec={rates.enrich}
        />
        <PipelineStageCard
          icon={PackageCheck}
          label="Writing"
          status={snap?.build?.status}
          isPaused={pipelineOverlay.isStagePaused('build')}
          onTogglePause={() => togglePause('build')}
          pauseBusy={pipelineOverlay.isStageBusy('build')}
          count={snap?.built ?? 0}
          total={buildTarget}
          perSec={rates.build}
        />
      </div>
    </ScrollArea>

    <!-- The log is a well inside the drawer: the grouped page colour reads as inset in both
         themes (a translucent fill with an opacity modifier did not). -->
    <div
      class="bg-background-grouped border-border flex min-h-0 flex-col border-t md:border-t-0 md:border-l"
    >
      <div
        class="text-muted-foreground border-border flex items-center justify-between border-b px-4 py-2.5 text-[12px] font-medium"
      >
        <span>Activity log</span>
      </div>
      <ScrollArea class="min-h-0 flex-1">
        <div
          role="log"
          aria-label="Import pipeline live log"
          aria-live="off"
          class="space-y-0.5 px-3 py-2"
        >
          {#if recent.length > 0}
            {#each recent as activity, i (activity.id)}
              <PipelineLogRow {activity} older={i >= LOG_FRESH_ROWS} />
            {/each}
          {:else}
            <p class="text-muted-foreground px-1 py-2 text-center text-[12px]">
              No recent activity yet.
            </p>
          {/if}
        </div>
      </ScrollArea>
    </div>
  </div>
</aside>

<AlertDialog.Root bind:open={confirmOpen}>
  <AlertDialog.Content>
    <AlertDialog.Header>
      <AlertDialog.Title>{confirmCopy.title}</AlertDialog.Title>
      <AlertDialog.Description>{confirmCopy.description}</AlertDialog.Description>
    </AlertDialog.Header>
    <AlertDialog.Footer>
      <AlertDialog.Cancel>Cancel</AlertDialog.Cancel>
      <AlertDialog.Action variant="destructive" onclick={confirmAction}
        >{confirmCopy.action}</AlertDialog.Action
      >
    </AlertDialog.Footer>
  </AlertDialog.Content>
</AlertDialog.Root>

<style>
  /* Slightly softer top shadow than the default Tailwind shadow-lg —
     mirrors `box-shadow: 0 -12px 40px rgba(0,0,0,0.08)` from the prototype. */
  .shadow-pipeline {
    box-shadow: 0 -12px 40px rgba(0, 0, 0, 0.08);
  }
</style>

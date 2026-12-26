import type { ApiOverviewActivity, ChatMessage, CleanEditProgress } from '#lib/api-client.ts';
import { formatBytesShort } from '#lib/formatters.ts';
import { resolveHistoryEmptyState, type HistoryRangeKey } from '#lib/history-empty-state.ts';
import { activityLabel, activitySubline } from '#lib/pipeline/recent-activity.ts';
import { formatSleepTimerRemaining } from '#lib/components/file-browser/now-playing/sleep-timer.ts';
import type { RepeatMode, SleepTimerMode } from '#lib/stores/player.svelte.ts';

/**
 * Concise, button-free announcement copy helpers shared across global banners,
 * real-time chat, pipeline status/log updates, and filtered views.
 */

export function libraryOfflineAnnouncement(offlineLabel: string): string {
  return `Library ${offlineLabel} directory unreachable. The pipeline is paused and resumes automatically when you reconnect.`;
}

export function qualityGradingErrorAnnouncement(
  lastError: { code?: string | null; message?: string | null } | null
): string | null {
  if (!lastError) return null;
  if (lastError.code === 'out_of_credits') {
    return 'AI quality grading is paused because your OpenRouter account is out of credits. Add credits to resume grading automatically.';
  }
  return `AI quality grading is failing: ${lastError.message ?? 'unknown error'}.`;
}

export function versionUpdateAnnouncement(version: string): string {
  return `MusicHoarder ${version} is available.`;
}

export function repeatModeAnnouncement(mode: RepeatMode): string {
  if (mode === 'one') return 'Repeat one';
  if (mode === 'all') return 'Repeat all';
  return 'Repeat off';
}

export function sleepTimerAnnouncement(mode: SleepTimerMode, remainingSeconds: number): string {
  if (mode === 'duration') {
    return `Sleep timer: pausing in ${formatSleepTimerRemaining(remainingSeconds)}.`;
  }
  if (mode === 'end_of_track') {
    return 'Sleep timer: pausing at end of track.';
  }
  return 'Sleep timer cancelled.';
}

function summarizeChatMessage(message: ChatMessage): string {
  const raw =
    message.text?.trim() ||
    message.notice?.trim() ||
    (message.share ? 'shared music' : message.link ? 'shared a link' : 'sent a message');
  return raw.length > 160 ? `${raw.slice(0, 157)}…` : raw;
}

export function incomingChatAnnouncement(
  senderTitle: string,
  incomingPeerMessages: readonly ChatMessage[]
): string | null {
  if (incomingPeerMessages.length === 0) return null;
  if (incomingPeerMessages.length === 1) {
    return `New message from ${senderTitle}: ${summarizeChatMessage(incomingPeerMessages[0])}`;
  }
  return `${incomingPeerMessages.length} new messages from ${senderTitle}`;
}

export function quoteJumpAnnouncement(senderTitle: string, message: ChatMessage): string {
  const summary = summarizeChatMessage(message);
  if (message.mine) return `Jumped to your message: ${summary}`;
  const sender = senderTitle.trim() || 'sender';
  return `Jumped to message from ${sender}: ${summary}`;
}

export type PipelineCoarseState = 'idle' | 'running' | 'paused';

export function pipelineStateAnnouncement(
  previous: PipelineCoarseState | null,
  next: PipelineCoarseState
): string | null {
  if (previous === null || previous === next) return null;
  if (next === 'running') return 'Import pipeline running.';
  if (next === 'paused') return 'Import pipeline paused.';
  return previous === 'running' ? 'Import pipeline completed.' : 'Import pipeline idle.';
}

export function pipelineActivityFailureAnnouncement(
  failures: readonly ApiOverviewActivity[]
): string | null {
  if (failures.length === 0) return null;
  const first = failures[0];
  const detail = activitySubline(first);
  if (failures.length === 1) return `Import failed: ${detail}`;
  return `${failures.length} import failures, including ${detail}`;
}

export function pipelineActivityMilestoneAnnouncement(
  activities: readonly ApiOverviewActivity[]
): string | null {
  if (activities.length === 0) return null;
  const first = activities[0];
  const label = activityLabel(first);
  const detail = activitySubline(first);
  if (activities.length === 1) return `${label}: ${detail}`;
  return `${activities.length} pipeline updates, latest: ${label} ${detail}`;
}

export function wishlistFilterAnnouncement(
  filterLabel: string,
  isAll: boolean,
  count: number
): string {
  if (count === 0) {
    return isAll ? 'No wishlist items yet.' : `No wishlist items (${filterLabel.toLowerCase()}).`;
  }
  return `${filterLabel} filter: ${count} ${count === 1 ? 'item' : 'items'}.`;
}

export function wishlistLoadMoreAnnouncement(added: number, shown: number, total: number): string {
  const safeTotal = Math.max(shown, total);
  if (added <= 0) {
    return `No more tracks loaded. Showing ${shown.toLocaleString()} of ${safeTotal.toLocaleString()}.`;
  }
  const noun = added === 1 ? 'track' : 'tracks';
  return `Loaded ${added.toLocaleString()} more ${noun}. Showing ${shown.toLocaleString()} of ${safeTotal.toLocaleString()}.`;
}

export function trackSortAnnouncement(columnLabel: string, direction: 'asc' | 'desc'): string {
  return `Sorted by ${columnLabel}, ${direction === 'asc' ? 'ascending' : 'descending'}`;
}

export function trackSelectionAnnouncement(count: number, maxLimit?: number): string {
  if (count <= 0) return 'Selection cleared.';
  const noun = count === 1 ? 'track' : 'tracks';
  if (maxLimit !== undefined && count >= maxLimit) {
    return `${count.toLocaleString()} ${noun} selected (maximum batch size).`;
  }
  return `${count.toLocaleString()} ${noun} selected.`;
}

export function playlistCustomOrderAnnouncement(): string {
  return 'Sorted by Custom order';
}

export function playlistImportPreviewAnnouncement(matched: number, total: number): string {
  if (matched <= 0) {
    return 'No tracks matched your library';
  }
  const safeTotal = Math.max(matched, total);
  const noun = safeTotal === 1 ? 'track' : 'tracks';
  return `${matched.toLocaleString()} of ${safeTotal.toLocaleString()} ${noun} matched your library`;
}

export function playlistImportBulkSelectionAnnouncement(
  selectedCount: number,
  totalCount: number
): string {
  if (selectedCount <= 0) {
    return 'All matched tracks deselected.';
  }
  if (selectedCount >= totalCount) {
    const noun = totalCount === 1 ? 'track' : 'tracks';
    return `All ${totalCount.toLocaleString()} matched ${noun} selected.`;
  }
  return `${selectedCount.toLocaleString()} of ${totalCount.toLocaleString()} matched tracks selected.`;
}

export function videoVolumeAnnouncement(level: number): string {
  const pct = Math.round(Math.max(0, Math.min(1, level)) * 100);
  return `Volume ${pct}%`;
}

export function videoSkipAnnouncement(totalSeconds: number): string | null {
  if (totalSeconds === 0) return null;
  const abs = Math.abs(totalSeconds);
  const unit = abs === 1 ? 'second' : 'seconds';
  return totalSeconds < 0 ? `Back ${abs} ${unit}` : `Forward ${abs} ${unit}`;
}

export function musicVideoAuditAnnouncement(audit: {
  measured: number;
  staticCount: number;
}): string {
  if (audit.measured === 0) {
    return 'No stored videos could be measured.';
  }
  const checked = `${audit.measured} ${audit.measured === 1 ? 'video' : 'videos'}`;
  if (audit.staticCount === 0) {
    return `Scanned ${checked}: no still-image videos found.`;
  }
  const stillLabel = audit.staticCount === 1 ? 'still image' : 'still images';
  return `Scanned ${checked}: ${audit.staticCount} ${stillLabel} found.`;
}

export function qualityListAnnouncement(shown: number, total: number | null): string {
  if (shown === 0) return 'No tracks in this bucket.';
  if (total != null && total > shown) {
    return `Showing ${shown.toLocaleString()} of ${total.toLocaleString()} tracks.`;
  }
  return `${shown.toLocaleString()} ${shown === 1 ? 'track' : 'tracks'}.`;
}

export function historySummaryAnnouncement(opts: {
  count: number;
  totalEvents: number;
  problemCount: number;
  problemsOnly: boolean;
  anythingInWindow: boolean;
  hasSelectedCategories?: boolean;
  range?: HistoryRangeKey;
}): string {
  if (opts.count === 0) {
    return resolveHistoryEmptyState({
      problemsOnly: opts.problemsOnly,
      hasSelectedCategories: opts.hasSelectedCategories ?? opts.anythingInWindow,
      anythingInWindow: opts.anythingInWindow,
      range: opts.range ?? '7'
    }).announcement;
  }
  const eventLabel = `${opts.totalEvents.toLocaleString()} ${opts.totalEvents === 1 ? 'event' : 'events'}`;
  if (opts.problemCount > 0 && !opts.problemsOnly) {
    const verb = opts.problemCount === 1 ? 'needs' : 'need';
    return `${eventLabel}, ${opts.problemCount.toLocaleString()} ${verb} a look.`;
  }
  return `${eventLabel}.`;
}

export function albumProviderMatchAnnouncement(
  status: 'linked' | 'localOnly' | 'pending' | 'error'
): string {
  switch (status) {
    case 'linked':
      return 'Album linked to providers.';
    case 'localOnly':
      return 'No provider match found. Album is local only.';
    case 'error':
      return 'Could not check provider matches.';
    case 'pending':
      return 'Still checking provider matches.';
  }
}

export function albumGradeAnnouncement(grade: {
  graded?: boolean;
  verdict?: string | null;
  score?: number | null;
}): string {
  if (grade.graded && grade.verdict) {
    return grade.score != null
      ? `Graded ${grade.verdict}, score ${grade.score}.`
      : `Graded ${grade.verdict}.`;
  }
  return 'Grading complete.';
}

export type SearchStatusAnnouncementOptions = {
  query: string;
  shown: number;
  total: number;
  singular: string;
  plural: string;
};

/**
 * Format a polite search/filter status message for screen readers:
 * - Cleared query (`query.trim() === ''`): announces restored total (or `''` when total <= 0).
 * - Zero matches: `No <plural> match "<query>".`
 * - Non-zero matches: `<shown> <singular|plural> matching "<query>".`
 */
export function searchStatusAnnouncement({
  query,
  shown,
  total,
  singular,
  plural
}: SearchStatusAnnouncementOptions): string {
  const trimmed = query.trim();
  if (!trimmed) {
    if (total <= 0) return '';
    return `Showing all ${total.toLocaleString()} ${total === 1 ? singular : plural}.`;
  }
  if (shown === 0) return `No ${plural} match "${trimmed}".`;
  return `${shown.toLocaleString()} ${shown === 1 ? singular : plural} matching "${trimmed}".`;
}

export function peoplePickerStatusAnnouncement(
  query: string,
  shown: number,
  total: number
): string {
  return searchStatusAnnouncement({ query, shown, total, singular: 'person', plural: 'people' });
}

export function cleanEditScanStartAnnouncement(alreadyRunning = false): string {
  return alreadyRunning ? 'Clean edit check already running.' : 'Clean edit check started.';
}

export function cleanEditScanStoppingAnnouncement(): string {
  return 'Stopping clean edit check.';
}

export function cleanEditScanProgressAnnouncement(
  progress: Pick<CleanEditProgress, 'processed' | 'total'>
): string {
  if (progress.total <= 0) {
    return 'Checking library for clean edits.';
  }
  const noun = progress.total === 1 ? 'song' : 'songs';
  return `Checking ${progress.processed.toLocaleString()} of ${progress.total.toLocaleString()} ${noun}.`;
}

export function cleanEditScanCompleteAnnouncement(
  foundCount: number,
  stoppedReason?: string | null
): string {
  const foundSummary =
    foundCount === 0
      ? 'No clean edits found.'
      : foundCount === 1
        ? '1 clean edit found.'
        : `${foundCount.toLocaleString()} clean edits found.`;
  return stoppedReason
    ? `Clean edit check stopped. ${foundSummary}`
    : `Clean edit check complete. ${foundSummary}`;
}

export function cleanEditRetryAnnouncement(
  title: string | null | undefined,
  statusLine: string | null
): string {
  const name = title?.trim() || 'song';
  return statusLine
    ? `Retried explicit search for ${name}: ${statusLine}.`
    : `Retried explicit search for ${name}.`;
}

export function downloadSizeAnnouncement(bytes: number, freeBytes: number | null): string {
  const sizeText = `About ${formatBytesShort(bytes)}.`;
  if (freeBytes === null) return sizeText;
  if (bytes <= freeBytes) {
    return `${sizeText} This phone has ${formatBytesShort(freeBytes)} free.`;
  }
  return `${sizeText} This phone has only ${formatBytesShort(freeBytes)} free, so not every song will fit.`;
}

export type PairingCodeKind = 'pairing-qr' | 'quick-connect';

export type PairingCountdownMilestone = 'ready' | 'one-minute' | 'thirty-seconds' | 'expired';

function formatPairingValidityDuration(ttlSeconds: number): string {
  const safeSeconds = Math.max(1, Math.round(ttlSeconds));
  if (safeSeconds >= 60) {
    const minutes = Math.round(safeSeconds / 60);
    return `${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
  }
  return `${safeSeconds} ${safeSeconds === 1 ? 'second' : 'seconds'}`;
}

export function pairingCountdownAnnouncement(
  kind: PairingCodeKind,
  milestone: PairingCountdownMilestone,
  ttlSeconds = 300
): string {
  const isQr = kind === 'pairing-qr';
  switch (milestone) {
    case 'ready': {
      const duration = formatPairingValidityDuration(ttlSeconds);
      return isQr
        ? `Pairing QR code ready. Valid for ${duration}.`
        : `6-digit Quick Connect code ready. Valid for ${duration}.`;
    }
    case 'one-minute':
      return isQr
        ? 'Pairing QR code expires in 1 minute.'
        : 'Quick Connect code expires in 1 minute.';
    case 'thirty-seconds':
      return isQr
        ? 'Pairing QR code expires in 30 seconds.'
        : 'Quick Connect code expires in 30 seconds.';
    case 'expired':
      return isQr
        ? 'This pairing QR code has expired. Generate a new one.'
        : 'This 6-digit code has expired. Request a fresh code to try again.';
  }
}

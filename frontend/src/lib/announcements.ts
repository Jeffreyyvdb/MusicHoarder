import type { ApiOverviewActivity, ChatMessage } from '#lib/api-client.ts';
import { activityLabel, activitySubline } from '#lib/pipeline/recent-activity.ts';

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

export function discoverSearchAnnouncement(query: string, count: number): string {
  if (count === 0) return `No playlists match "${query}".`;
  return `${count} ${count === 1 ? 'playlist' : 'playlists'} matching "${query}".`;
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

export function trackSortAnnouncement(columnLabel: string, direction: 'asc' | 'desc'): string {
  return `Sorted by ${columnLabel}, ${direction === 'asc' ? 'ascending' : 'descending'}`;
}

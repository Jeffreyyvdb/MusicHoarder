import type { LivePoliteness } from '#lib/stores/live-announcer.svelte.ts';

export type WishlistFeedback = {
  type: 'success' | 'error';
  message: string;
};

export type FeedbackTarget = 'sheet' | 'page';

/**
 * Routes settings/source mutation feedback into the mobile Download settings sheet when that sheet
 * is open, and to the page-top banner otherwise (desktop, or mobile toolbar actions outside the sheet).
 */
export function resolveSettingsFeedbackTarget(
  compact: boolean,
  settingsOpen: boolean
): FeedbackTarget {
  return compact && settingsOpen ? 'sheet' : 'page';
}

export function feedbackAnnouncementPoliteness(feedback: WishlistFeedback): LivePoliteness {
  return feedback.type === 'error' ? 'assertive' : 'polite';
}

export function autoSyncFeedbackMessage(sourceName: string, autoSync: boolean): string {
  return autoSync ? `Auto-sync on for “${sourceName}”.` : `Auto-sync off for “${sourceName}”.`;
}

export function removeSourceFeedbackMessage(sourceName: string): string {
  return `Removed “${sourceName}”.`;
}

export function retryItemErrorToast(
  title: string,
  err: unknown
): { message: string; description: string | undefined } {
  return {
    message: `Couldn't retry “${title}”`,
    description: err instanceof Error ? err.message : undefined
  };
}

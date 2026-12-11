import { describe, expect, it } from 'vitest';
import {
  autoSyncFeedbackMessage,
  feedbackAnnouncementPoliteness,
  removeSourceFeedbackMessage,
  resolveSettingsFeedbackTarget,
  retryItemErrorToast
} from './wishlist-feedback.ts';

describe('resolveSettingsFeedbackTarget', () => {
  it('routes to sheet when compact and Download settings sheet is open', () => {
    expect(resolveSettingsFeedbackTarget(true, true)).toBe('sheet');
  });

  it('routes to page when compact and sheet is closed', () => {
    expect(resolveSettingsFeedbackTarget(true, false)).toBe('page');
  });

  it('routes to page on desktop even if settingsOpen is true', () => {
    expect(resolveSettingsFeedbackTarget(false, true)).toBe('page');
    expect(resolveSettingsFeedbackTarget(false, false)).toBe('page');
  });
});

describe('feedbackAnnouncementPoliteness', () => {
  it('uses assertive politeness for errors and polite for successes', () => {
    expect(feedbackAnnouncementPoliteness({ type: 'error', message: 'Failed' })).toBe('assertive');
    expect(feedbackAnnouncementPoliteness({ type: 'success', message: 'Saved' })).toBe('polite');
  });
});

describe('wishlist feedback copy helpers', () => {
  it('formats auto-sync status messages for on and off states', () => {
    expect(autoSyncFeedbackMessage('Discover Weekly', true)).toBe(
      'Auto-sync on for “Discover Weekly”.'
    );
    expect(autoSyncFeedbackMessage('Discover Weekly', false)).toBe(
      'Auto-sync off for “Discover Weekly”.'
    );
  });

  it('formats source removal confirmation message', () => {
    expect(removeSourceFeedbackMessage('Discover Weekly')).toBe('Removed “Discover Weekly”.');
  });

  it('builds retry error toast payload with Error message description', () => {
    expect(retryItemErrorToast('Midnight Sun', new Error('Network unavailable'))).toEqual({
      message: "Couldn't retry “Midnight Sun”",
      description: 'Network unavailable'
    });
  });

  it('omits description when retry error is not an Error instance', () => {
    expect(retryItemErrorToast('Midnight Sun', 'raw failure')).toEqual({
      message: "Couldn't retry “Midnight Sun”",
      description: undefined
    });
  });
});

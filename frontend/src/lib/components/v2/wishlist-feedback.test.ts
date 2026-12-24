import { describe, expect, it } from 'vitest';
import { resolveSettingsFeedbackTarget } from './wishlist-feedback.ts';

describe('resolveSettingsFeedbackTarget', () => {
  it('routes to sheet when compact and Download settings sheet is open', () => {
    expect(resolveSettingsFeedbackTarget(true, true)).toBe('sheet');
  });

  it('routes to page on desktop even if settingsOpen is true', () => {
    expect(resolveSettingsFeedbackTarget(false, true)).toBe('page');
    expect(resolveSettingsFeedbackTarget(false, false)).toBe('page');
  });
});

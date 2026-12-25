import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { AppAlertCategory } from '#lib/api-client.ts';
import type { PushState } from '#lib/push/web-push.ts';

const state = vi.hoisted(() => ({
  offersChats: true,
  isNativeShell: false,
  user: { id: 'user-1', role: 'Member' } as { id: string; role: string } | null
}));

vi.mock('$app/state', () => ({
  page: {
    get data() {
      return { user: state.user };
    },
    url: new URL('http://localhost/settings?tab=preferences')
  }
}));

vi.mock('#lib/native/ios-limits.ts', () => ({
  offersChats: () => state.offersChats
}));

vi.mock('#lib/native/shell.ts', () => ({
  isNativeShell: () => state.isNativeShell
}));

vi.mock('#lib/analytics/tracking-choice.svelte.ts', () => ({
  trackingChoice: {
    available: false,
    allowed: false,
    set: vi.fn()
  }
}));

vi.mock('svelte-sonner', () => ({
  toast: Object.assign(vi.fn(), {
    error: vi.fn(),
    success: vi.fn(),
    warning: vi.fn(),
    info: vi.fn()
  })
}));

import PreferencesSection from '#lib/components/settings/PreferencesSection.svelte';
import { createSettingsState } from '#lib/components/settings/settings-state.svelte.ts';

function renderPreferences(opts: {
  admin?: boolean;
  pushStatus: PushState | null;
  appAlertCategories: AppAlertCategory[] | null;
}) {
  const settingsState = createSettingsState();
  settingsState.account.pushLoadedForUserId = 'user-1';
  settingsState.account.pushStatus = opts.pushStatus;
  settingsState.account.pushAppAlertCategories = opts.appAlertCategories;
  settingsState.account.scrobblingLoaded = true;
  settingsState.account.scrobblingStatus = null;

  return render(PreferencesSection, {
    props: {
      admin: opts.admin ?? false,
      demo: false,
      settingsState
    }
  }).body;
}

beforeEach(() => {
  state.offersChats = true;
  state.isNativeShell = false;
  state.user = { id: 'user-1', role: 'Member' };
});

describe('PreferencesSection notifications gating', () => {
  it('hides the Notifications section on iOS when the server reports zero eligible alert categories', () => {
    state.offersChats = false;
    state.isNativeShell = true;

    const html = renderPreferences({
      admin: false,
      pushStatus: 'unavailable',
      appAlertCategories: []
    });

    expect(html).not.toContain('Notifications');
    expect(html).not.toContain('Push notifications on this device');
    expect(html).not.toContain('Notifications are unavailable');
  });

  it('shows admin and web-followed release copy with web management footer on iOS for owner/hosted admin', () => {
    state.offersChats = false;
    state.isNativeShell = true;

    const html = renderPreferences({
      admin: true,
      pushStatus: 'on',
      appAlertCategories: ['releases', 'admin']
    });

    expect(html).toContain('Notifications');
    expect(html).toContain('Push notifications on this device');
    expect(html).toContain('Account alerts and new releases from artists you follow on the web');
    expect(html).toContain('Send a test notification');
    expect(html).toContain('Saved per account on this device. Manage followed artists on the web.');
  });

  it('shows admin-only copy without followed-artist footer on iOS for a non-owner admin in Folders mode', () => {
    state.offersChats = false;
    state.isNativeShell = true;

    const html = renderPreferences({
      admin: true,
      pushStatus: 'off',
      appAlertCategories: ['admin']
    });

    expect(html).toContain('Notifications');
    expect(html).toContain('Account deletion requests and server alerts');
    expect(html).toContain('Saved per account on this device.');
    expect(html).not.toContain('Manage followed artists on the web.');
  });

  it('shows web-followed release copy on iOS for a Hosted-mode member with DownloadMusic', () => {
    state.offersChats = false;
    state.isNativeShell = true;

    const html = renderPreferences({
      admin: false,
      pushStatus: 'on',
      appAlertCategories: ['releases']
    });

    expect(html).toContain('Notifications');
    expect(html).toContain('New releases from artists you follow on the web');
    expect(html).toContain('Send a test notification');
    expect(html).toContain('Saved per account on this device. Manage followed artists on the web.');
    expect(html).not.toContain('Messages');
  });

  it('preserves Web Push copy and visibility on browsers where chats are offered', () => {
    state.offersChats = true;
    state.isNativeShell = false;

    const html = renderPreferences({
      admin: false,
      pushStatus: 'on',
      appAlertCategories: []
    });

    expect(html).toContain('Notifications');
    expect(html).toContain('Messages, shared songs, and new releases');
    expect(html).toContain('Send a test notification');
    expect(html).toContain('Saved per account on this device.');
    expect(html).not.toContain('Manage followed artists on the web.');
  });
});

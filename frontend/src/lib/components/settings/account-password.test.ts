import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { createSettingsState } from './settings-state.svelte.ts';

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/settings?tab=account'),
  data: {
    user: {
      id: 'admin-1',
      email: 'admin@example.com',
      displayName: 'Admin',
      role: 'Admin',
      isAdmin: true,
      capabilities: [],
      hasPassword: true,
      emailDeliveryConfigured: false
    } as Record<string, unknown>,
    appVersion: null
  }
}));

vi.mock('$app/env', () => ({
  browser: false
}));

vi.mock('#lib/analytics/tracking-choice.svelte.ts', () => ({
  trackingChoice: { available: false, allowed: false, set: vi.fn() }
}));
vi.mock('$app/state', () => ({
  page: pageState
}));

vi.mock('$app/navigation', () => ({
  refreshAll: vi.fn()
}));

import AccountSection from './AccountSection.svelte';

describe('AccountSection password controls and copy', () => {
  it('shows Password controls and accurate sign-in copy for an admin with a local password', () => {
    pageState.data.user = {
      id: 'admin-1',
      email: 'admin@example.com',
      displayName: 'Admin',
      role: 'Admin',
      isAdmin: true,
      capabilities: [],
      hasPassword: true,
      emailDeliveryConfigured: false
    };

    const { body } = render(AccountSection, {
      props: { admin: true, demo: false, settingsState: createSettingsState() }
    });

    expect(body).not.toContain('there are no passwords');
    expect(body).toContain('You sign in with your password, an emailed link, or a passkey.');
    expect(body).toContain('Password');
    expect(body).toContain('tabindex="-1"');
    expect(body).toContain('Local password');
    expect(body).toContain('Change password');
    expect(body).toContain('Remove password');
    expect(body).toContain('data-alert-dialog-trigger');
  });

  it('offers Set a password for a passwordless member', () => {
    pageState.data.user = {
      id: 'member-1',
      email: 'member@example.com',
      displayName: 'Member',
      role: 'Member',
      isAdmin: false,
      capabilities: [],
      hasPassword: false,
      emailDeliveryConfigured: true
    };

    const { body } = render(AccountSection, {
      props: { admin: false, demo: false, settingsState: createSettingsState() }
    });

    expect(body).not.toContain('there are no passwords');
    expect(body).toContain('Password');
    expect(body).toContain('No password set');
    expect(body).toContain('Set a password');
  });

  it('hides Password controls for the demo account', () => {
    pageState.data.user = {
      id: 'demo-1',
      email: 'demo@musichoarder.local',
      displayName: 'Demo',
      role: 'Demo',
      isAdmin: false,
      capabilities: [],
      hasPassword: false,
      emailDeliveryConfigured: false
    };

    const { body } = render(AccountSection, {
      props: { admin: false, demo: true, settingsState: createSettingsState() }
    });

    expect(body).not.toContain('Change password');
    expect(body).not.toContain('Set a password');
    expect(body).not.toContain('Remove password');
  });
});

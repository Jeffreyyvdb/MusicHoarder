import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/settings?tab=account')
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

import ScrobblingCard from '#lib/components/settings/ScrobblingCard.svelte';
import { createSettingsState } from '#lib/components/settings/settings-state.svelte.ts';
import type { ScrobblingStatusResponse } from '#lib/api-client.ts';

function makeStatus(overrides: Partial<ScrobblingStatusResponse> = {}): ScrobblingStatusResponse {
  return {
    lastFmAppConfigured: true,
    lastFmConnected: true,
    lastFmUsername: 'alex_fm',
    listenBrainzConnected: true,
    listenBrainzBaseUrl: 'https://api.listenbrainz.org',
    listenBrainzUsername: 'alex_lb',
    sendNowPlaying: true,
    queue: {
      pendingCount: 0,
      failedCount: 3,
      lastScrobbledAtUtc: null,
      lastError: 'ListenBrainz returned 503 Service Unavailable'
    },
    ...overrides
  };
}

describe('ScrobblingCard', () => {
  it('renders collapsed ListenBrainz credentials, destructive Disconnect buttons, and Delivery queue recovery controls when connected with failures', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus();

    const html = render(ScrobblingCard, {
      props: { admin: true, settingsState }
    }).body;

    // Connected states
    expect(html).toContain('Connected as alex_fm');
    expect(html).toContain('Connected as alex_lb');
    // ListenBrainz form collapsed behind Edit toggle
    expect(html).toContain('Edit');
    expect(html).not.toContain('lb-user-token');
    expect(html).not.toContain('lb-server-url');
    // Destructive disconnect styling
    expect(html).toContain('text-destructive-text');
    // Delivery queue controls
    expect(html).toContain('3 failed');
    expect(html).toContain('Last error: ListenBrainz returned 503 Service Unavailable');
    expect(html).toContain('Refresh delivery queue');
    expect(html).toContain('Retry failed');
    expect(html).toContain('Clear failed');
  });

  it('expands the ListenBrainz form when disconnected and hides Retry/Clear when no failures exist', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus({
      listenBrainzConnected: false,
      listenBrainzUsername: null,
      queue: {
        pendingCount: 0,
        failedCount: 0,
        lastScrobbledAtUtc: null,
        lastError: null
      }
    });

    const html = render(ScrobblingCard, {
      props: { admin: false, settingsState }
    }).body;

    expect(html).toContain('lb-user-token');
    expect(html).not.toContain('Retry failed');
    expect(html).not.toContain('Clear failed');
    expect(html).toContain('All caught up');
    expect(html).toContain('Refresh delivery queue');
  });

  function extractInputTag(html: string, id: string): string {
    const match = html.match(new RegExp(`<input\\b[^>]*\\bid="${id}"[^>]*>`));
    if (!match) throw new Error(`Expected <input id="${id}"> to be rendered`);
    return match[0];
  }

  it('omits aria-invalid and aria-describedby on ListenBrainz inputs when feedback is absent', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus({
      listenBrainzConnected: false,
      listenBrainzUsername: null
    });

    const html = render(ScrobblingCard, {
      props: { admin: true, settingsState }
    }).body;

    const serverUrlInput = extractInputTag(html, 'lb-server-url');
    const userTokenInput = extractInputTag(html, 'lb-user-token');

    expect(serverUrlInput).not.toContain('aria-invalid=');
    expect(serverUrlInput).not.toContain('aria-describedby=');
    expect(userTokenInput).not.toContain('aria-invalid=');
    expect(userTokenInput).not.toContain('aria-describedby=');
    expect(html).not.toContain('id="lb-feedback-error"');
  });

  it('omits aria-invalid and aria-describedby on ListenBrainz inputs when feedback has a success tone', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus({
      listenBrainzConnected: false,
      listenBrainzUsername: null
    });

    const html = render(ScrobblingCard, {
      props: {
        admin: true,
        settingsState,
        initialLbFeedback: { tone: 'success', message: 'Connected as alex_lb.' }
      }
    }).body;

    const serverUrlInput = extractInputTag(html, 'lb-server-url');
    const userTokenInput = extractInputTag(html, 'lb-user-token');

    expect(serverUrlInput).not.toContain('aria-invalid=');
    expect(serverUrlInput).not.toContain('aria-describedby=');
    expect(userTokenInput).not.toContain('aria-invalid=');
    expect(userTokenInput).not.toContain('aria-describedby=');
    expect(html).not.toContain('id="lb-feedback-error"');
    expect(html).toContain('role="status"');
    expect(html).toContain('Connected as alex_lb.');
  });

  it('links both ListenBrainz inputs to lb-feedback-error when feedback has an error tone', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus({
      listenBrainzConnected: false,
      listenBrainzUsername: null
    });

    const html = render(ScrobblingCard, {
      props: {
        admin: true,
        settingsState,
        initialLbFeedback: { tone: 'error', message: 'Invalid ListenBrainz user token.' }
      }
    }).body;

    const serverUrlInput = extractInputTag(html, 'lb-server-url');
    const userTokenInput = extractInputTag(html, 'lb-user-token');

    expect(serverUrlInput).toContain('aria-invalid="true"');
    expect(serverUrlInput).toContain('aria-describedby="lb-feedback-error"');
    expect(userTokenInput).toContain('aria-invalid="true"');
    expect(userTokenInput).toContain('aria-describedby="lb-feedback-error"');
    expect(html).toContain('id="lb-feedback-error"');
    expect(html).toContain('role="alert"');
    expect(html).toContain('Invalid ListenBrainz user token.');
  });

  it('links the user token input to lb-feedback-error for non-admin users when feedback has an error tone', () => {
    const settingsState = createSettingsState();
    settingsState.account.scrobblingLoaded = true;
    settingsState.account.scrobblingStatus = makeStatus({
      listenBrainzConnected: false,
      listenBrainzUsername: null
    });

    const html = render(ScrobblingCard, {
      props: {
        admin: false,
        settingsState,
        initialLbFeedback: { tone: 'error', message: 'Invalid ListenBrainz user token.' }
      }
    }).body;

    const userTokenInput = extractInputTag(html, 'lb-user-token');

    expect(html).not.toContain('id="lb-server-url"');
    expect(userTokenInput).toContain('aria-invalid="true"');
    expect(userTokenInput).toContain('aria-describedby="lb-feedback-error"');
    expect(html).toContain('id="lb-feedback-error"');
    expect(html).toContain('role="alert"');
  });
});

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
});

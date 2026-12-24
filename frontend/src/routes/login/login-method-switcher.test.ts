import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/login')
}));

vi.mock('$app/state', () => ({
  page: pageState
}));

import LoginPage from './+page.svelte';

describe('/login method switcher', () => {
  it('renders the Email link / Password segmented switcher defaulting to Email link when passwordLoginEnabled is true', () => {
    pageState.url = new URL('http://localhost/login');
    const { body } = render(LoginPage, {
      props: {
        data: {
          inApp: false,
          switching: false,
          currentUser: null,
          setupRequired: false,
          passwordLoginEnabled: true,
          appVersion: null
        }
      }
    });

    expect(body).toContain('role="tablist"');
    expect(body).toContain('aria-label="Sign-in method"');
    expect(body).toContain('Email link');
    expect(body).toContain('Password');
    expect(body).toContain('id="login-method-tab-email"');
    expect(body).toContain('id="login-method-panel-email"');
    expect(body).toContain('Send me a magic link');
    expect(body).toContain('autocomplete="email webauthn"');
    expect(body).not.toContain('id="login-password"');
  });

  it('omits the method switcher when passwordLoginEnabled is false', () => {
    pageState.url = new URL('http://localhost/login');
    const { body } = render(LoginPage, {
      props: {
        data: {
          inApp: false,
          switching: false,
          currentUser: null,
          setupRequired: false,
          passwordLoginEnabled: false,
          appVersion: null
        }
      }
    });

    expect(body).not.toContain('aria-label="Sign-in method"');
    expect(body).toContain('Send me a magic link');
    expect(body).toContain('autocomplete="email webauthn"');
  });
});

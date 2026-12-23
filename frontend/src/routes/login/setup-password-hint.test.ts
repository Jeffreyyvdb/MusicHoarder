import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

const pageState = vi.hoisted(() => ({
  url: new URL('http://localhost/login')
}));

vi.mock('$app/state', () => ({
  page: pageState
}));

import LoginPage from './+page.svelte';

const HERE = dirname(fileURLToPath(import.meta.url));

function renderLogin(overrides: {
  inApp?: boolean;
  switching?: boolean;
  setupRequired?: boolean;
  passwordLoginEnabled?: boolean;
}) {
  return render(LoginPage, {
    props: {
      data: {
        appVersion: null,
        inApp: false,
        switching: false,
        currentUser: null,
        setupRequired: false,
        passwordLoginEnabled: false,
        ...overrides
      }
    }
  }).body;
}

describe('/login admin setup password hint', () => {
  it('renders a persistent 12-character hint and binds aria-describedby at rest', () => {
    const body = renderLogin({ setupRequired: true });

    const inputMatch = body.match(/<input[^>]*id="setup-password"[^>]*>/);
    expect(inputMatch).not.toBeNull();
    const inputTag = inputMatch![0];
    expect(inputTag).toContain('aria-describedby="setup-password-hint"');
    expect(inputTag).toContain('minlength="12"');
    expect(inputTag).not.toContain('aria-invalid=');
    expect(inputTag).not.toContain('placeholder="At least 12 characters"');

    const hintMatch = body.match(/<p[^>]*id="setup-password-hint"[^>]*>[\s\S]*?<\/p>/);
    expect(hintMatch).not.toBeNull();
    const hintTag = hintMatch![0];
    expect(hintTag).toContain('Use at least 12 characters.');
    expect(hintTag).not.toContain('role="alert"');
    expect(hintTag).not.toContain('aria-live=');

    expect(body).not.toContain('id="setup-password-error"');
  });

  it('orders setup-password-error before setup-password-hint when validation fails', () => {
    const src = readFileSync(resolve(HERE, '+page.svelte'), 'utf8');

    expect(src).toMatch(
      /aria-describedby=\{passwordError\s*\?\s*'setup-password-error setup-password-hint'\s*:\s*'setup-password-hint'\}/
    );
    expect(src).toContain('id="setup-password-error"');
    expect(src).toContain('role="alert"');
    expect(src).toContain('id="setup-password-hint"');
    expect(src).toContain('Use at least {MIN_PASSWORD_LENGTH} characters.');
  });

  it('leaves standard password sign-in unchanged', () => {
    const body = renderLogin({ setupRequired: false, passwordLoginEnabled: true });

    expect(body).toContain('id="login-method-tab-password"');
    expect(body).not.toContain('id="setup-password"');
    expect(body).not.toContain('id="setup-password-hint"');
  });
});

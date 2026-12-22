import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRawSnippet, type Component, type Snippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/state', () => ({
  page: { data: {} }
}));

vi.mock('#lib/components/v2/AccountAvatar.svelte', () => ({
  avatar: createRawSnippet(() => ({ render: () => '<span></span>' }))
}));

import FieldRow from './FieldRow.svelte';
import PeopleCard from './PeopleCard.svelte';
import ProviderModulesPanel from './ProviderModulesPanel.svelte';
import StatusLine from './StatusLine.svelte';
import {
  joinDescribedBy,
  normalizeFieldErrors,
  validateGrantFields,
  type FieldRowContext
} from './field-wiring.ts';

const HERE = dirname(fileURLToPath(import.meta.url));
const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
  render(component, { props }).body;

const textSnippet = (text: string) =>
  createRawSnippet(() => ({ render: () => `<span>${text}</span>` }));

const makeInputControl = (id: string, capture?: (ctx: FieldRowContext) => void) =>
  createRawSnippet<[FieldRowContext]>((getCtx) => ({
    render: () => {
      const ctx = getCtx();
      capture?.(ctx);
      const attrs = [
        `id="${id}"`,
        ctx.invalid ? 'aria-invalid="true"' : '',
        ctx.describedBy ? `aria-describedby="${ctx.describedBy}"` : ''
      ]
        .filter(Boolean)
        .join(' ');
      return `<input ${attrs} />`;
    }
  })) as Snippet<[FieldRowContext]>;

describe('field-wiring helpers', () => {
  it('joins describedBy IDs in order and omits empty entries', () => {
    expect(joinDescribedBy(undefined, null, false, '  ')).toBeUndefined();
    expect(joinDescribedBy('field-error', 'field-hint')).toBe('field-error field-hint');
    expect(joinDescribedBy(false, 'field-hint')).toBe('field-hint');
    expect(joinDescribedBy('first-err', undefined, 'second-err', 'hint')).toBe(
      'first-err second-err hint'
    );
  });

  it('normalizes single and array errors, dropping blank values', () => {
    expect(normalizeFieldErrors(null)).toEqual([]);
    expect(normalizeFieldErrors(undefined)).toEqual([]);
    expect(normalizeFieldErrors('   ')).toEqual([]);
    expect(normalizeFieldErrors('Bad value')).toEqual(['Bad value']);
    expect(normalizeFieldErrors(['First', '  ', 'Second'])).toEqual(['First', 'Second']);
  });

  it('validates PeopleCard grant fields per scope', () => {
    expect(validateGrantFields('album', '', '')).toEqual({
      artistError: null,
      albumError: 'Pick an album from your library.'
    });
    expect(validateGrantFields('album', 'Daft Punk', '  ')).toEqual({
      artistError: null,
      albumError: 'Pick an album from your library.'
    });
    expect(validateGrantFields('album', '  ', 'Discovery')).toEqual({
      artistError: null,
      albumError: 'Pick an album from your library.'
    });
    expect(validateGrantFields('album', 'Daft Punk', 'Discovery')).toEqual({
      artistError: null,
      albumError: null
    });
    expect(validateGrantFields('artist', '', '')).toEqual({
      artistError: 'Pick an artist from your library.',
      albumError: null
    });
    expect(validateGrantFields('artist', 'Daft Punk', '')).toEqual({
      artistError: null,
      albumError: null
    });
    expect(validateGrantFields('library', '', '')).toEqual({
      artistError: null,
      albumError: null
    });
  });
});

describe('StatusLine', () => {
  it('defaults to role="alert" for errors and role="status" for success', () => {
    const errBody = html(StatusLine, { tone: 'error', children: textSnippet('Failed') });
    expect(errBody).toContain('role="alert"');
    expect(errBody).toContain('Failed');

    const okBody = html(StatusLine, { tone: 'success', children: textSnippet('Saved') });
    expect(okBody).toContain('role="status"');
    expect(okBody).toContain('Saved');
  });

  it('renders optional id and respects role overrides including null', () => {
    const withId = html(StatusLine, {
      tone: 'error',
      id: 'spotify-save-error',
      children: textSnippet('Invalid credentials')
    });
    expect(withId).toContain('id="spotify-save-error"');
    expect(withId).toContain('role="alert"');

    const customRole = html(StatusLine, {
      tone: 'error',
      role: 'none',
      children: textSnippet('Detail')
    });
    expect(customRole).toContain('role="none"');

    const noRole = html(StatusLine, {
      tone: 'error',
      role: null,
      children: textSnippet('Nested error')
    });
    expect(noRole).not.toContain('role=');
  });
});

describe('FieldRow', () => {
  it('generates deterministic hintId from `for` and wires describedBy when only hint is set', () => {
    let seen: FieldRowContext | undefined;
    const body = html(FieldRow, {
      label: 'Client secret',
      for: 'client-secret',
      hint: 'Already saved.',
      control: makeInputControl('client-secret', (ctx) => (seen = ctx))
    });

    expect(seen).toEqual({
      describedBy: 'client-secret-hint',
      invalid: undefined,
      hintId: 'client-secret-hint',
      errorId: 'client-secret-error'
    });
    expect(body).toContain('id="client-secret" aria-describedby="client-secret-hint"');
    expect(body).not.toContain('aria-invalid');
    expect(body).toContain('<p id="client-secret-hint"');
    expect(body).toContain('Already saved.');
  });

  it('orders errorId before hintId in describedBy and sets invalid=true when both are present', () => {
    let seen: FieldRowContext | undefined;
    const body = html(FieldRow, {
      label: 'API key',
      for: 'instance-api-key',
      hint: 'Set. Enter a new value to replace it.',
      error: 'Must be at least 16 characters.',
      control: makeInputControl('instance-api-key', (ctx) => (seen = ctx))
    });

    expect(seen).toEqual({
      describedBy: 'instance-api-key-error instance-api-key-hint',
      invalid: true,
      hintId: 'instance-api-key-hint',
      errorId: 'instance-api-key-error'
    });
    expect(body).toContain(
      'id="instance-api-key" aria-invalid="true" aria-describedby="instance-api-key-error instance-api-key-hint"'
    );
    expect(body).toContain('id="instance-api-key-error"');
    expect(body).toContain('id="instance-api-key-hint"');
    expect(body.match(/role="alert"/g)).toHaveLength(1);
  });

  it('wraps multiple errors in a single errorId container with one role="alert"', () => {
    const body = html(FieldRow, {
      label: 'Base URL',
      for: 'instance-base-url',
      error: ['Must start with https://', 'Must not include a query string'],
      control: makeInputControl('instance-base-url')
    });

    expect(body).toContain(
      'id="instance-base-url" aria-invalid="true" aria-describedby="instance-base-url-error"'
    );
    expect(body).toContain('<div id="instance-base-url-error" role="alert"');
    expect(body).toContain('Must start with https://');
    expect(body).toContain('Must not include a query string');
    expect(body.match(/role="alert"/g)).toHaveLength(1);
  });

  it('omits aria-invalid and aria-describedby when error is empty and hint is absent', () => {
    let seen: FieldRowContext | undefined;
    const body = html(FieldRow, {
      label: 'Artist',
      for: 'grant-artist-1',
      error: ['', '   '],
      control: makeInputControl('grant-artist-1', (ctx) => (seen = ctx))
    });

    expect(seen?.describedBy).toBeUndefined();
    expect(seen?.invalid).toBeUndefined();
    expect(body).not.toContain('aria-invalid');
    expect(body).not.toContain('aria-describedby');
    expect(body).not.toContain('role="alert"');
  });

  it('supports read-only rows without `for` using plain children and $props.id() fallback', () => {
    const body = html(FieldRow, {
      label: 'Redirect URI',
      hint: textSnippet('Add this exact URI.'),
      children: textSnippet('https://example.test/callback')
    });

    expect(body).toContain('<span');
    expect(body).not.toContain('<label');
    expect(body).toContain('https://example.test/callback');
    expect(body).toMatch(/<p id="[^"]+-hint"/);
    expect(body).toContain('Add this exact URI.');
  });
});

describe('Settings forms ARIA wiring', () => {
  it('renders PeopleCard invite email field cleanly without stale error state', () => {
    const body = html(PeopleCard, { personId: null });
    expect(body).toContain('for="invite-email"');
    expect(body).toContain('id="invite-email"');
    expect(body).not.toContain('id="invite-email-error"');
  });

  it('wires InstanceSettingsCard editable fields through FieldRow without duplicate StatusLines', () => {
    const src = readFileSync(resolve(HERE, 'InstanceSettingsCard.svelte'), 'utf8');
    expect(src.match(/error=\{errors\}/g)).toHaveLength(2);
    expect(src.match(/aria-invalid=\{invalid\}/g)).toHaveLength(2);
    expect(src.match(/aria-describedby=\{describedBy\}/g)).toHaveLength(2);
    expect(src).not.toContain('{#each errors as message');
  });

  it('wires YouTubeCookiesCard textarea to error StatusLine and helper paragraph IDs', () => {
    const src = readFileSync(resolve(HERE, 'YouTubeCookiesCard.svelte'), 'utf8');
    expect(src).toContain('aria-invalid={sheetError ? true : undefined}');
    expect(src).toContain("sheetError ? 'youtube-cookies-error' : undefined");
    expect(src).toContain("'youtube-cookies-hint'");
    expect(src).toContain('oninput={() => (sheetError = null)}');
    expect(src).toContain('<StatusLine id="youtube-cookies-error" tone="error">');
    expect(src).toContain('<p id="youtube-cookies-hint"');
  });

  it('wires PeopleCard grant and invite fields to inline FieldRow errors instead of toast-only validation', () => {
    const src = readFileSync(resolve(HERE, 'PeopleCard.svelte'), 'utf8');
    expect(src).not.toContain("toast.error('Enter the artist name.')");
    expect(src).not.toContain("toast.error('Enter the album title.')");
    expect(src).toMatch(
      /error=\{[^}]*grantAlbumError\[friend\.id\][^}]*grantArtistError\[friend\.id\][^}]*\}/
    );
    expect(src.match(/<PeopleLibraryPicker\b/g)).toHaveLength(1);
    expect(src).toContain('error={inviteError}');
    expect(src).toContain('clearGrantErrors(friend.id)');
  });

  it('wires Settings Spotify, account name, and passkey inputs to section StatusLine IDs', () => {
    const sourcesSrc = readFileSync(resolve(HERE, 'SourcesSection.svelte'), 'utf8');
    expect(sourcesSrc).toContain(
      "saveResult && !saveResult.success ? 'spotify-save-error' : undefined"
    );
    expect(sourcesSrc).toContain("spotifyError ? 'spotify-error' : undefined");

    const accountSrc = readFileSync(resolve(HERE, 'AccountSection.svelte'), 'utf8');
    expect(accountSrc).toContain('<StatusLine id="account-name-error" tone="error">');
    expect(accountSrc).toContain('<StatusLine id="passkey-name-error" tone="error">');
    expect(accountSrc).toContain('oninput={() => (nameError = null)}');
    expect(accountSrc).toContain('oninput={() => (passkeyError = null)}');
  });

  it('renders Configure links in ProviderModulesPanel for admins and omits them for non-admins', () => {
    const categories = [
      {
        id: 'enrichment',
        label: 'Enrichment',
        description: 'Metadata lookup sources.',
        supportsOrdering: true,
        providers: [
          {
            id: 'enrichment:acoustid',
            category: 'enrichment',
            displayName: 'AcoustID',
            description: 'Audio fingerprint lookup.',
            enabled: true,
            defaultEnabled: true,
            enabledOverridden: false,
            priority: 100,
            defaultPriority: 100,
            priorityOverridden: false,
            supportsOrdering: true,
            ready: false,
            readinessReason: 'Add your AcoustID API key in Keys and integrations.',
            settingsTab: 'instance',
            settingsGroup: 'acoustid',
            updatedAtUtc: null
          },
          {
            id: 'enrichment:spotify',
            category: 'enrichment',
            displayName: 'Spotify',
            description: 'Spotify catalog matching.',
            enabled: true,
            defaultEnabled: true,
            enabledOverridden: false,
            priority: 200,
            defaultPriority: 200,
            priorityOverridden: false,
            supportsOrdering: true,
            ready: false,
            readinessReason: 'Add your Spotify Client ID and Client Secret in Sources.',
            settingsTab: 'sources',
            settingsGroup: null,
            updatedAtUtc: null
          }
        ]
      },
      {
        id: 'integrations',
        label: 'Integrations',
        description: 'External services.',
        supportsOrdering: false,
        providers: [
          {
            id: 'integration:navidrome',
            category: 'integrations',
            displayName: 'Navidrome',
            description: 'Two-way like sync.',
            enabled: false,
            defaultEnabled: false,
            enabledOverridden: false,
            priority: 200,
            defaultPriority: 200,
            priorityOverridden: false,
            supportsOrdering: false,
            ready: false,
            readinessReason:
              'Add your Navidrome server URL, username, and password in Keys and integrations.',
            settingsTab: 'instance',
            settingsGroup: 'navidrome',
            updatedAtUtc: null
          }
        ]
      }
    ];

    const adminBody = html(ProviderModulesPanel, {
      categories,
      admin: true,
      demo: false,
      onCategoriesChange: () => {}
    });
    expect(adminBody).toContain('Open Keys and integrations');
    expect(adminBody).toContain('href="/settings?tab=instance"');
    expect(adminBody).toContain('href="/settings?tab=instance&amp;group=acoustid"');
    expect(adminBody).toContain('Configure in Keys and integrations · AcoustID');
    expect(adminBody).toContain('href="/settings?tab=sources"');
    expect(adminBody).toContain('Configure in Sources');
    expect(adminBody).toContain('href="/settings?tab=instance&amp;group=navidrome"');
    expect(adminBody).toContain('Configure in Keys and integrations · Navidrome');

    const nonAdminBody = html(ProviderModulesPanel, {
      categories,
      admin: false,
      demo: false,
      onCategoriesChange: () => {}
    });
    expect(nonAdminBody).toContain('Add your AcoustID API key in Keys and integrations.');
    expect(nonAdminBody).not.toContain('href="/settings?tab=instance"');
    expect(nonAdminBody).not.toContain('href="/settings?tab=instance&amp;group=acoustid"');
    expect(nonAdminBody).not.toContain('href="/settings?tab=sources"');
    expect(nonAdminBody).not.toContain('Open Keys and integrations');
  });
});

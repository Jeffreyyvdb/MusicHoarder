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
import ProviderModulesPanel from './ProviderModulesPanel.svelte';
import { validateGrantFields, type FieldRowContext } from './field-wiring.ts';

const html = <P extends Record<string, unknown>>(component: Component<P>, props: P) =>
  render(component, { props }).body;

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
});

describe('Settings forms ARIA wiring', () => {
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
    const labels = adminBody.match(/<label\b[\s\S]*?<\/label>/g) ?? [];
    expect(labels.length).toBeGreaterThan(0);
    for (const label of labels) expect(label).not.toMatch(/<a\b/);

    const nonAdminBody = html(ProviderModulesPanel, {
      categories,
      admin: false,
      onCategoriesChange: () => {}
    });
    expect(nonAdminBody).toContain('Add your AcoustID API key in Keys and integrations.');
    expect(nonAdminBody).not.toContain('href="/settings?tab=instance"');
    expect(nonAdminBody).not.toContain('href="/settings?tab=instance&amp;group=acoustid"');
    expect(nonAdminBody).not.toContain('href="/settings?tab=sources"');
    expect(nonAdminBody).not.toContain('Open Keys and integrations');
  });
});

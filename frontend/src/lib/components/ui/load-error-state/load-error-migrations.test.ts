import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import ProviderModulesPanel from '#lib/components/settings/ProviderModulesPanel.svelte';

vi.mock('$app/state', () => ({
  page: {
    data: { user: { id: 'u1', email: 'admin@example.com', role: 'Admin', isAdmin: true } },
    url: new URL('http://localhost/settings')
  }
}));

describe('Migrated LoadErrorState views', () => {
  it('renders LoadErrorState inside GroupedList.Section in ProviderModulesPanel when onRetry is provided', () => {
    const { body } = render(ProviderModulesPanel, {
      props: {
        categories: null,
        failed: true,
        onRetry: vi.fn(),
        onCategoriesChange: vi.fn()
      }
    });

    expect(body).toContain('data-slot="grouped-list-section"');
    expect(body).toContain('Provider modules');
    expect(body).toContain('role="alert"');
    expect(body).toContain('aria-live="off"');
    expect(body).toContain('Couldn’t load provider settings');
    expect(body).toContain('Try again');
  });
});

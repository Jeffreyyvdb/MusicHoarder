import type { ComponentProps } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import InboxQueueStates from '#lib/components/v2/inbox/InboxQueueStates.svelte';
import ProviderModulesPanel from '#lib/components/settings/ProviderModulesPanel.svelte';

vi.mock('$app/state', () => ({
  page: {
    data: { user: { id: 'u1', email: 'admin@example.com', role: 'Admin', isAdmin: true } },
    url: new URL('http://localhost/settings')
  }
}));

type QueueProps = ComponentProps<typeof InboxQueueStates>;

describe('Migrated LoadErrorState views', () => {
  it('renders LoadErrorState in InboxQueueStates error branch with alert role and Retry button', () => {
    const props: QueueProps = {
      state: 'error',
      message: 'The server did not respond.',
      onretry: vi.fn()
    };
    const { body } = render(InboxQueueStates, { props: props as never });

    expect(body).toContain('role="alert"');
    expect(body).toContain('aria-live="off"');
    expect(body).toContain("Couldn't load this queue");
    expect(body).toContain('The server did not respond.');
    expect(body).toContain('Retry');
  });

  it('supports a custom title in InboxQueueStates error branch', () => {
    const props: QueueProps = {
      state: 'error',
      title: "Couldn't load duplicates",
      message: '502 Bad Gateway',
      onretry: vi.fn()
    };
    const { body } = render(InboxQueueStates, { props: props as never });

    expect(body).toContain("Couldn't load duplicates");
    expect(body).toContain('502 Bad Gateway');
  });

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

  it('disables the retry button in ProviderModulesPanel while loading is true', () => {
    const { body } = render(ProviderModulesPanel, {
      props: {
        categories: null,
        failed: true,
        loading: true,
        onRetry: vi.fn(),
        onCategoriesChange: vi.fn()
      }
    });

    expect(body).toContain('Try again');
    expect(body).toContain('disabled');
  });

  it('renders an accessible role="alert" fallback row in ProviderModulesPanel when onRetry is omitted', () => {
    const { body } = render(ProviderModulesPanel, {
      props: {
        categories: null,
        failed: true,
        onCategoriesChange: vi.fn()
      }
    });

    expect(body).toContain('data-slot="grouped-list-section"');
    expect(body).toContain('role="alert"');
    expect(body).toContain('Unavailable');
    expect(body).not.toContain('Try again');
  });
});

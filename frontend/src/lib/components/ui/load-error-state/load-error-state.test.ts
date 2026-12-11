import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { LoadErrorState } from './index.ts';

describe('LoadErrorState', () => {
  it('renders the row variant inside a GroupedList.Section with alert role and Retry button', () => {
    const { body } = render(LoadErrorState, {
      props: {
        variant: 'row',
        title: "Couldn't load quality rollups",
        detail: 'Gateway timeout',
        onRetry: vi.fn()
      }
    });

    expect(body).toContain('data-slot="grouped-list-section"');
    expect(body).toContain('data-slot="grouped-list-row"');
    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load quality rollups");
    expect(body).toContain('Gateway timeout');
    expect(body).toContain('Retry');
    expect(body).toContain('h-11');
    expect(body).toContain('md:h-8');
  });

  it('omits GroupedList.Section wrapper in row variant when grouped is false', () => {
    const { body } = render(LoadErrorState, {
      props: {
        variant: 'row',
        grouped: false,
        title: "Couldn't load provider attempts",
        detail: '502 Bad Gateway',
        onRetry: vi.fn()
      }
    });

    expect(body).not.toContain('data-slot="grouped-list-section"');
    expect(body).toContain('data-slot="grouped-list-row"');
    expect(body).toContain('502 Bad Gateway');
  });

  it('renders the banner variant as a non-blocking alert bar with disabled Retry when retrying', () => {
    const { body } = render(LoadErrorState, {
      props: {
        variant: 'banner',
        title: "Couldn't refresh stats",
        detail: 'The server did not respond in time.',
        onRetry: vi.fn(),
        retrying: true
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't refresh stats");
    expect(body).toContain('The server did not respond in time.');
    expect(body).toContain('disabled');
    expect(body).toContain('h-11');
    expect(body).toContain('md:h-8');
  });

  it('renders the empty variant with Retry button and optional secondaryLink', () => {
    const { body } = render(LoadErrorState, {
      props: {
        variant: 'empty',
        title: "Couldn't load this track",
        detail: 'Network offline',
        onRetry: vi.fn(),
        secondaryLink: { label: 'Back to library', href: '/library' }
      }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('aria-live="off"');
    expect(body).toContain("Couldn't load this track");
    expect(body).toContain('Network offline');
    expect(body).toContain('Retry');
    expect(body).toContain('href="/library"');
    expect(body).toContain('Back to library');
  });

  it('sets aria-live="off" by default on all variants and omits it when announce is false', () => {
    for (const variant of ['row', 'banner', 'empty'] as const) {
      const announced = render(LoadErrorState, {
        props: {
          variant,
          title: 'Failed to load',
          detail: 'Timeout',
          onRetry: vi.fn()
        }
      });
      expect(announced.body).toContain('role="alert"');
      expect(announced.body).toContain('aria-live="off"');

      const manual = render(LoadErrorState, {
        props: {
          variant,
          title: 'Failed to load',
          detail: 'Timeout',
          announce: false,
          onRetry: vi.fn()
        }
      });
      expect(manual.body).toContain('role="alert"');
      expect(manual.body).not.toContain('aria-live="off"');
    }
  });
});

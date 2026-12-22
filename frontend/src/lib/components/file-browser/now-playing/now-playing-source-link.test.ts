import { ListMusic } from '@lucide/svelte';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import NowPlayingModeButton from './NowPlayingModeButton.svelte';
import NowPlayingSourceLink from './NowPlayingSourceLink.svelte';

describe('NowPlayingSourceLink', () => {
  it('renders the playback source link with data-drag-ignore and accessible label', () => {
    const { body } = render(NowPlayingSourceLink, {
      props: {
        source: { label: 'Discovery', href: '/album/discovery' },
        onNavigate: vi.fn()
      }
    });

    expect(body).toContain('<a ');
    expect(body).toContain('href="/album/discovery"');
    expect(body).toContain('data-drag-ignore');
    expect(body).toContain('aria-label="Started from Discovery. Open source"');
    expect(body).toContain('Discovery');
    expect(body).toContain('<svg');
  });

  it('renders a flex-1 fallback spacer when source is null', () => {
    const { body } = render(NowPlayingSourceLink, {
      props: {
        source: null,
        onNavigate: vi.fn()
      }
    });

    expect(body).toContain('<div class="flex-1"></div>');
    expect(body).not.toContain('<a ');
    expect(body).not.toContain('data-drag-ignore');
  });
});

describe('NowPlayingModeButton Queue ARIA semantics', () => {
  it('sets aria-current="true" instead of aria-pressed when wide and active', () => {
    const { body } = render(NowPlayingModeButton, {
      props: {
        label: 'Queue',
        icon: ListMusic,
        active: true,
        wide: true,
        onclick: vi.fn()
      }
    });

    expect(body).toContain('aria-current="true"');
    expect(body).not.toContain('aria-pressed');
  });

  it('sets aria-pressed="true" instead of aria-current when narrow and active', () => {
    const { body } = render(NowPlayingModeButton, {
      props: {
        label: 'Queue',
        icon: ListMusic,
        active: true,
        wide: false,
        onclick: vi.fn()
      }
    });

    expect(body).toContain('aria-pressed="true"');
    expect(body).not.toContain('aria-current');
  });
});

import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';

let mobileViewport = false;

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/discover'),
    data: {
      user: {
        id: 'u1',
        email: 'user@example.com',
        role: 'Member',
        isAdmin: false,
        capabilities: []
      }
    }
  }
}));
vi.mock('#lib/hooks/is-mobile.svelte.ts', () => ({
  IsMobile: class {
    get current() {
      return mobileViewport;
    }
  }
}));

const { default: PageToolbarV2 } = await import('./PageToolbarV2.svelte');

describe('PageToolbarV2 headingTag', () => {
  beforeEach(() => {
    mobileViewport = false;
  });

  it('renders explicit h2 and h3 heading tags across desktop and compact branches', () => {
    const desktopH2 = render(PageToolbarV2, {
      props: { title: 'Alex', headingTag: 'h2' }
    }).body;
    expect(desktopH2.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/)?.[0] ?? '').toContain('Alex');
    expect(desktopH2).not.toContain('<h1');

    mobileViewport = true;
    const compactLargeH2 = render(PageToolbarV2, {
      props: { title: 'Alex', largeTitle: true, headingTag: 'h2' }
    }).body;
    const largeH2 = compactLargeH2.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/)?.[0] ?? '';
    expect(largeH2).toContain('text-large-title');
    expect(largeH2).toContain('Alex');
    expect(compactLargeH2).not.toContain('<h1');

    const compactInlineH3 = render(PageToolbarV2, {
      props: { title: 'Alex', largeTitle: false, headingTag: 'h3' }
    }).body;
    const inlineH3 = compactInlineH3.match(/<h3\b[^>]*>[\s\S]*?<\/h3>/)?.[0] ?? '';
    expect(inlineH3).toContain('text-headline');
    expect(inlineH3).toContain('Alex');
    expect(compactInlineH3).not.toContain('<h1');
  });
});

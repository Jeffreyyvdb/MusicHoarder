import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: {
    data: {
      user: {
        id: 'u1',
        email: 'admin@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: []
      },
      appVersion: '1.0.0'
    },
    url: new URL('http://localhost/overview')
  }
}));

vi.mock('@lucide/svelte', () => {
  const Icon = () => {};
  return new Proxy(
    { __esModule: true },
    {
      has(_target, prop) {
        return typeof prop === 'string' && prop !== 'then';
      },
      get(target, prop) {
        if (prop === 'then' || typeof prop === 'symbol') return undefined;
        return prop in target ? target[prop as keyof typeof target] : Icon;
      }
    }
  );
});

vi.mock('#lib/components/ui/sidebar/index.ts', () => {
  const PassThrough = (
    renderer: unknown,
    props?: { children?: (r: unknown) => void; child?: (r: unknown, args: unknown) => void }
  ) => {
    if (props?.children) props.children(renderer);
    else if (props?.child) props.child(renderer, { props: {} });
  };
  return {
    useSidebar: () => ({
      isMobile: false,
      open: true,
      openMobile: false,
      state: 'expanded'
    }),
    Root: PassThrough,
    Header: PassThrough,
    Content: PassThrough,
    Footer: PassThrough,
    Menu: PassThrough,
    MenuItem: PassThrough,
    MenuButton: PassThrough
  };
});

vi.mock('#lib/components/ui/dropdown-menu/index.ts', () => {
  const Stub = () => {};
  return { Root: Stub, Trigger: Stub, Content: Stub, Item: Stub };
});
vi.mock('#lib/components/v2/PlaylistNameSheet.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/v2/PlaylistCover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/file-browser/Cover.svelte', () => ({ default: () => {} }));
vi.mock('#lib/components/BrandMark.svelte', () => ({ default: () => {} }));

vi.mock('#lib/stores/library-feed.svelte.ts', () => ({
  libraryFeedStore: {
    feedFor: () => ({
      pinned: [],
      items: [],
      localTrackCount: 0,
      localNeedsReviewCount: 0,
      likedCount: 0,
      hasSynced: false
    })
  }
}));

const { default: AppSidebarV2 } = await import('./AppSidebarV2.svelte');

describe('AppSidebarV2 Server & Pipeline disclosure accessibility', () => {
  it('omits aria-controls when serverOpen is false and leaves #sidebar-server-menu unmounted', () => {
    const { body } = render(AppSidebarV2);

    const toggleMatch = body.match(/<button\b[^>]*data-mh-server-footer-toggle=""[^>]*>/);
    expect(toggleMatch).not.toBeNull();
    const toggleTag = toggleMatch![0];

    expect(toggleTag).toContain('aria-expanded="false"');
    expect(toggleTag).not.toContain('aria-controls=');
    expect(body).not.toContain('id="sidebar-server-menu"');
  });

  it('emits aria-controls="sidebar-server-menu" matching the mounted menu when serverOpen is true', () => {
    const { body } = render(AppSidebarV2, {
      props: { serverOpen: true }
    });

    const toggleMatch = body.match(/<button\b[^>]*data-mh-server-footer-toggle=""[^>]*>/);
    expect(toggleMatch).not.toBeNull();
    const toggleTag = toggleMatch![0];

    expect(toggleTag).toContain('aria-expanded="true"');
    expect(toggleTag).toContain('aria-controls="sidebar-server-menu"');
    expect(body).toContain('<div id="sidebar-server-menu"');
  });
});

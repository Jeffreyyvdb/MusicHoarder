import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';

const ADMIN_USER = {
  id: 'u1',
  email: 'admin@example.com',
  role: 'Admin',
  isAdmin: true,
  capabilities: [] as string[]
};

const REQUESTER_USER = {
  id: 'u2',
  email: 'requester@example.com',
  role: 'Member',
  isAdmin: false,
  capabilities: ['DownloadMusic'] as string[]
};

const mockPage = {
  data: {
    user: ADMIN_USER,
    appVersion: '1.0.0'
  },
  url: new URL('http://localhost/overview')
};

const mockChatStore = { unreadTotal: 0 };
const mockInbox = { total: 0 };
const mockPipelineOverlay = { isAnyRunning: false };

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({
  goto: vi.fn()
}));
vi.mock('$app/state', () => ({
  page: mockPage
}));

vi.mock('@lucide/svelte', () => {
  const Icon = (
    renderer: { push: (chunk: string) => void },
    props?: { class?: string; 'aria-hidden'?: string | boolean }
  ) => {
    const classAttr = props?.class ? ` class="${props.class}"` : '';
    const ariaHiddenAttr =
      props?.['aria-hidden'] !== undefined ? ` aria-hidden="${String(props['aria-hidden'])}"` : '';
    renderer.push(`<svg data-mock-icon=""${classAttr}${ariaHiddenAttr}></svg>`);
  };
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

vi.mock('#lib/stores/chat.svelte.ts', () => ({
  chatStore: mockChatStore
}));
vi.mock('#lib/stores/nav-badges.svelte.ts', () => ({
  inboxCounts: () => mockInbox
}));
vi.mock('#lib/stores/pipeline-overlay.svelte.ts', () => ({
  pipelineOverlay: mockPipelineOverlay
}));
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

function getNavLinks(body: string): string[] {
  return [...body.matchAll(/<a\b[^>]*data-mh-nav-item=""[^>]*>[\s\S]*?<\/a>/g)].map((m) => m[0]);
}

function findNavLink(body: string, href: string): string {
  const link = getNavLinks(body).find((html) => html.includes(`href="${href}"`));
  expect(link, `expected nav link for ${href}`).toBeDefined();
  return link!;
}

beforeEach(() => {
  mockPage.data.user = ADMIN_USER;
  mockPage.url = new URL('http://localhost/overview');
  mockChatStore.unreadTotal = 0;
  mockInbox.total = 0;
  mockPipelineOverlay.isAnyRunning = false;
});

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

describe('AppSidebarV2 navLink snippet rendering', () => {
  it('renders primary nav links with data-mh-nav-item, active state, aria-hidden icons, and Chats unread badge', () => {
    mockChatStore.unreadTotal = 12;
    const { body } = render(AppSidebarV2);

    const home = findNavLink(body, '/overview');
    expect(home).toContain('data-mh-nav-item=""');
    expect(home).toContain('data-active="true"');
    expect(home).toContain('aria-current="page"');
    expect(home).toContain('min-h-8');
    expect(home).toMatch(/<svg\b[^>]*size-4[^>]*text-primary[^>]*aria-hidden="true"/);
    expect(home).toContain('<span class="text-nav flex-1 truncate">Home</span>');

    for (const [href, label] of [
      ['/discover', 'Discover'],
      ['/chats', 'Chats'],
      ['/listening', 'Listening']
    ] as const) {
      const link = findNavLink(body, href);
      expect(link).toContain('data-mh-nav-item=""');
      expect(link).not.toContain('data-active=');
      expect(link).not.toContain('aria-current=');
      expect(link).toMatch(/<svg\b[^>]*size-4[^>]*text-muted-foreground[^>]*aria-hidden="true"/);
      expect(link).toContain(`<span class="text-nav flex-1 truncate">${label}</span>`);
    }

    const chats = findNavLink(body, '/chats');
    expect(chats).toContain('text-nav-badge');
    expect(chats).toContain('>12</span>');
  });

  it('renders server submenu links with sub density, aria-hidden icons, pending count, and Pipeline indexing highlight', () => {
    mockPage.url = new URL('http://localhost/inbox');
    mockInbox.total = 7;
    mockPipelineOverlay.isAnyRunning = true;

    const { body } = render(AppSidebarV2, { props: { serverOpen: true } });

    const inbox = findNavLink(body, '/inbox');
    expect(inbox).toContain('data-mh-nav-item=""');
    expect(inbox).toContain('data-active="true"');
    expect(inbox).toContain('aria-current="page"');
    expect(inbox).toContain('min-h-[26px]');
    expect(inbox).toMatch(/<svg\b[^>]*size-3\.5[^>]*text-primary[^>]*aria-hidden="true"/);
    expect(inbox).toContain('<span class="text-nav flex-1 truncate">Review Inbox</span>');
    expect(inbox).toContain('text-nav-count');
    expect(inbox).toContain('>7</span>');

    // Pipeline is inactive on /inbox, yet its icon stays highlighted and its pulse dot renders while indexing.
    const pipeline = findNavLink(body, '/pipeline');
    expect(pipeline).toContain('data-mh-nav-item=""');
    expect(pipeline).not.toContain('data-active=');
    expect(pipeline).not.toContain('aria-current=');
    expect(pipeline).toMatch(/<svg\b[^>]*size-3\.5[^>]*text-primary[^>]*aria-hidden="true"/);
    expect(pipeline).toContain('mh-v2-pulse size-1.5');

    for (const [href, label] of [
      ['/add', 'Add &amp; Sources'],
      ['/manage', 'Manage']
    ] as const) {
      const link = findNavLink(body, href);
      expect(link).toContain('data-mh-nav-item=""');
      expect(link).toContain('min-h-[26px]');
      expect(link).not.toContain('data-active=');
      expect(link).not.toContain('aria-current=');
      expect(link).toMatch(/<svg\b[^>]*size-3\.5[^>]*text-muted-foreground[^>]*aria-hidden="true"/);
      expect(link).toContain(`<span class="text-nav flex-1 truncate">${label}</span>`);
    }
  });

  it('renders footer Settings link with aria-hidden="true" on its icon and active state on /settings', () => {
    mockPage.url = new URL('http://localhost/settings');
    const { body } = render(AppSidebarV2);

    const settings = findNavLink(body, '/settings');
    expect(settings).toContain('data-mh-nav-item=""');
    expect(settings).toContain('data-active="true"');
    expect(settings).toContain('aria-current="page"');
    expect(settings).toContain('min-h-7');
    expect(settings).toMatch(/<svg\b[^>]*aria-hidden="true"/);
    expect(settings).toMatch(/<svg\b[^>]*size-4[^>]*text-primary/);
    expect(settings).toContain('<span class="text-nav flex-1 truncate">Settings</span>');
  });

  it('renders footer Add & Sources link for non-admin requesters with footer density and aria-hidden icon', () => {
    mockPage.data.user = REQUESTER_USER;
    mockPage.url = new URL('http://localhost/add');
    const { body } = render(AppSidebarV2);

    const add = findNavLink(body, '/add');
    expect(add).toContain('data-mh-nav-item=""');
    expect(add).toContain('data-active="true"');
    expect(add).toContain('aria-current="page"');
    expect(add).toContain('min-h-7');
    expect(add).toMatch(/<svg\b[^>]*size-4[^>]*text-primary[^>]*aria-hidden="true"/);
    expect(add).toContain('<span class="text-nav flex-1 truncate">Add &amp; Sources</span>');
  });
});

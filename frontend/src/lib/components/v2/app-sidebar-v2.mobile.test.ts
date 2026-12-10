import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

let mobileFlag = true;

const feedForMock = vi.fn(() => ({
  pinned: [],
  items: [],
  localTrackCount: 0,
  localNeedsReviewCount: 0,
  likedCount: 0,
  hasSynced: false
}));
const queryLibraryFeedMock = vi.fn();
const queryLibraryItemsMock = vi.fn(() => []);
const queryLibraryPinnedMock = vi.fn(() => []);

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
      get isMobile() {
        return mobileFlag;
      },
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
    feedFor: feedForMock
  }
}));

vi.mock('#lib/library-feed.ts', async (importOriginal) => ({
  ...(await importOriginal<typeof import('#lib/library-feed.ts')>()),
  queryLibraryFeed: queryLibraryFeedMock,
  queryLibraryItems: queryLibraryItemsMock,
  queryLibraryPinned: queryLibraryPinnedMock
}));

const { default: AppSidebarV2 } = await import('./AppSidebarV2.svelte');

describe('AppSidebarV2 mobile guard', () => {
  it('does not read libraryFeedStore or query the library feed while sidebar.isMobile is true', () => {
    feedForMock.mockClear();
    queryLibraryFeedMock.mockClear();
    queryLibraryItemsMock.mockClear();
    queryLibraryPinnedMock.mockClear();

    mobileFlag = true;
    const mobileRender = render(AppSidebarV2);

    expect(mobileRender.body).not.toContain('Your Library');
    expect(feedForMock).not.toHaveBeenCalled();
    expect(queryLibraryFeedMock).not.toHaveBeenCalled();
    expect(queryLibraryItemsMock).not.toHaveBeenCalled();
    expect(queryLibraryPinnedMock).not.toHaveBeenCalled();

    mobileFlag = false;
    const desktopRender = render(AppSidebarV2);

    expect(desktopRender.body).toContain('Your Library');
    expect(feedForMock).toHaveBeenCalledWith(true);
    expect(queryLibraryFeedMock).not.toHaveBeenCalled();
    expect(queryLibraryPinnedMock).toHaveBeenCalled();
    expect(queryLibraryItemsMock).toHaveBeenCalled();
  });

  it('guards the scroll-edge $effect with if (sidebar.isMobile) return before reading sidebarTotalCount', () => {
    const source = readFileSync(join(import.meta.dirname, 'AppSidebarV2.svelte'), 'utf8');
    expect(source).toMatch(
      /\$effect\(\(\) => \{\s*if \(sidebar\.isMobile\) return;\s*void libraryFilter;\s*void sidebarTotalCount;/
    );
  });
});

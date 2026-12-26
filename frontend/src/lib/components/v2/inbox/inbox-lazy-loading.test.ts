import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { ADMIN, MEMBER } from '#lib/testing/test-page.ts';

const pageState = await vi.hoisted(async () => {
  const { ADMIN, testPage } = await import('#lib/testing/test-page.ts');
  const page = testPage('/inbox', {
    ...ADMIN,
    id: 'admin-1',
    email: 'admin@example.com',
    displayName: 'Admin',
    capabilities: []
  });
  return { ...page, data: { ...page.data, appVersion: '2.5.0' } };
});

const badgeMocks = vi.hoisted(() => ({
  publishInboxQueueCount: vi.fn()
}));

type LazyRenderMode = 'none' | 'loaded' | 'error';

const lazyState = vi.hoisted(() => ({
  mode: 'none' as LazyRenderMode,
  reportedCount: 7 as number | null,
  calls: [] as Array<{
    active: boolean;
    keepMounted?: boolean;
    loadSource: string;
    hasFallback: boolean;
    hasError: boolean;
  }>
}));

const hubRenderCount = vi.hoisted(() => ({ count: 0 }));

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/state', () => ({
  page: pageState
}));
vi.mock('#lib/stores/nav-badges.svelte.ts', () => ({
  publishInboxQueueCount: badgeMocks.publishInboxQueueCount
}));
vi.mock('#lib/components/v2/GroupHubV2.svelte', () => ({
  default: (renderer: { push: (s: string) => void }, props: { group: string }) => {
    hubRenderCount.count += 1;
    renderer.push(`<div data-testid="group-hub" data-group="${props.group}"></div>`);
  }
}));
vi.mock('#lib/components/LazyOverlay.svelte', () => ({
  default: (
    renderer: { push: (s: string) => void },
    props: {
      active: boolean;
      keepMounted?: boolean;
      load: () => Promise<unknown>;
      children?: (
        r: unknown,
        component: (r2: unknown, p: { oncount?: (n: number | null) => void }) => void
      ) => void;
      fallback?: (r: unknown) => void;
      error?: (r: unknown, retry: () => void) => void;
    }
  ) => {
    lazyState.calls.push({
      active: props.active,
      keepMounted: props.keepMounted,
      loadSource: props.load.toString(),
      hasFallback: typeof props.fallback === 'function',
      hasError: typeof props.error === 'function'
    });

    if (lazyState.mode === 'loaded' && props.children) {
      const StubQueue = (
        r: { push: (s: string) => void },
        queueProps: { oncount?: (n: number | null) => void }
      ) => {
        queueProps.oncount?.(lazyState.reportedCount);
        r.push('<div data-testid="loaded-queue"></div>');
      };
      props.children(renderer, StubQueue as never);
    } else if (lazyState.mode === 'error' && props.error) {
      props.error(renderer, () => {});
    }
  }
}));

const { default: InboxV2 } = await import('#lib/components/v2/InboxV2.svelte');

function resetAllMocks() {
  badgeMocks.publishInboxQueueCount.mockReset();
  lazyState.mode = 'none';
  lazyState.reportedCount = 7;
  lazyState.calls.length = 0;
  hubRenderCount.count = 0;
  pageState.url = new URL('http://localhost/inbox');
  pageState.data.user = {
    ...ADMIN,
    id: 'admin-1',
    email: 'admin@example.com',
    displayName: 'Admin',
    capabilities: []
  };
}

describe('InboxV2 lazy queue loading and bundle boundaries', () => {
  beforeEach(resetAllMocks);

  it('renders GroupHubV2 on bare /inbox and invokes zero queue loaders', () => {
    pageState.url = new URL('http://localhost/inbox');

    const { body } = render(InboxV2);
    expect(body).toContain('data-testid="group-hub"');
    expect(body).toContain('data-group="inbox"');
    expect(hubRenderCount.count).toBe(1);
    expect(lazyState.calls).toHaveLength(0);
  });

  it.each([
    ['review', 'InboxTagReviewV2.svelte'],
    ['dupes', 'InboxDuplicatesV2.svelte'],
    ['artists', 'InboxArtistsV2.svelte'],
    ['albums', 'InboxAlbumsV2.svelte'],
    ['ai', 'InboxAiFlaggedV2.svelte']
  ] as const)(
    'opening ?tab=%s activates only %s with keepMounted=false and wires publishInboxQueueCount',
    (tab, expectedFile) => {
      lazyState.mode = 'loaded';
      lazyState.reportedCount = 12;
      pageState.url = new URL(`http://localhost/inbox?tab=${tab}`);

      const { body } = render(InboxV2);
      expect(body).toContain('data-testid="loaded-queue"');
      expect(hubRenderCount.count).toBe(0);

      expect(lazyState.calls).toHaveLength(1);
      expect(lazyState.calls[0]?.active).toBe(true);
      expect(lazyState.calls[0]?.keepMounted).toBe(false);
      expect(lazyState.calls[0]?.hasFallback).toBe(true);
      expect(lazyState.calls[0]?.hasError).toBe(true);
      expect(lazyState.calls[0]?.loadSource).toContain(expectedFile);
      expect(badgeMocks.publishInboxQueueCount).toHaveBeenCalledWith(tab, 12);
    }
  );

  it('preserves bare /inbox?song=<id> deep link by loading only InboxTagReviewV2', () => {
    lazyState.mode = 'loaded';
    lazyState.reportedCount = 3;
    pageState.url = new URL('http://localhost/inbox?song=42');

    const { body } = render(InboxV2);
    expect(body).toContain('data-testid="loaded-queue"');
    expect(hubRenderCount.count).toBe(0);
    expect(lazyState.calls).toHaveLength(1);
    expect(lazyState.calls[0]?.loadSource).toContain('InboxTagReviewV2.svelte');
    expect(badgeMocks.publishInboxQueueCount).toHaveBeenCalledWith('review', 3);
  });

  it('falls back to InboxTagReviewV2 when the requested tab is hidden from the account nav (?tab=albums)', () => {
    lazyState.mode = 'loaded';
    lazyState.reportedCount = 4;
    pageState.data.user = {
      ...MEMBER,
      id: 'member-1',
      email: 'member@example.com',
      displayName: 'Member'
    };
    pageState.url = new URL('http://localhost/inbox?tab=albums');

    const { body } = render(InboxV2);
    expect(body).toContain('data-testid="loaded-queue"');
    expect(hubRenderCount.count).toBe(0);
    expect(lazyState.calls).toHaveLength(1);
    expect(lazyState.calls[0]?.loadSource).toContain('InboxTagReviewV2.svelte');
    expect(lazyState.calls[0]?.loadSource).not.toContain('InboxAlbumsV2.svelte');
    expect(badgeMocks.publishInboxQueueCount).toHaveBeenCalledWith('review', 4);
  });

  it('renders an inline retryable LoadErrorState when the queue chunk fails to load', () => {
    lazyState.mode = 'error';
    pageState.url = new URL('http://localhost/inbox?tab=dupes');

    const { body } = render(InboxV2);
    expect(body).toContain('role="alert"');
    expect(body).toContain('Couldn’t load this queue');
    expect(body).toContain('Try again');
  });
});

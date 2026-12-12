import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { Skeleton, SkeletonRegion } from './index.ts';

const sampleChildren = createRawSnippet(() => ({
  render: () => '<div data-testid="placeholder-row"></div>'
}));

describe('Skeleton', () => {
  it('defaults to aria-hidden="true" so standalone skeletons stay decorative', () => {
    const { body } = render(Skeleton, { props: { class: 'h-4 w-24' } });
    expect(body).toContain('data-slot="skeleton"');
    expect(body).toContain('aria-hidden="true"');
    expect(body).toContain('motion-reduce:animate-none');
  });

  it('allows callers to override aria-hidden via restProps', () => {
    const { body } = render(Skeleton, { props: { 'aria-hidden': 'false' } });
    expect(body).toContain('aria-hidden="false"');
    expect(body).not.toContain('aria-hidden="true"');
  });
});

describe('SkeletonRegion', () => {
  it('renders role="status", aria-busy="true", aria-live="off", sr-only label, and aria-hidden children by default', () => {
    const { body } = render(SkeletonRegion, {
      props: {
        label: 'Loading conversations…',
        announceChannel: 'chats-loading',
        children: sampleChildren
      }
    });

    expect(body).toContain('data-slot="skeleton-region"');
    expect(body).toContain('role="status"');
    expect(body).toContain('aria-busy="true"');
    expect(body).toContain('aria-live="off"');
    expect(body).toContain('<span class="sr-only">Loading conversations…</span>');
    expect(body).toMatch(
      /<div aria-hidden="true"[^>]*>[\s\S]*data-testid="placeholder-row"[\s\S]*<\/div>/
    );
  });

  it('omits aria-live="off" when announce is false', () => {
    const { body } = render(SkeletonRegion, {
      props: {
        label: 'Loading share links…',
        announce: false,
        children: sampleChildren
      }
    });

    expect(body).toContain('role="status"');
    expect(body).toContain('aria-busy="true"');
    expect(body).not.toContain('aria-live="off"');
    expect(body).toContain('<span class="sr-only">Loading share links…</span>');
  });

  it('applies class to the status container and contentClass to the aria-hidden wrapper', () => {
    const { body } = render(SkeletonRegion, {
      props: {
        label: 'Loading performance snapshots…',
        class: 'outer-region',
        contentClass: 'grid grid-cols-3 gap-3',
        children: sampleChildren
      }
    });

    expect(body).toMatch(/role="status"[^>]*class="outer-region"/);
    expect(body).toMatch(/aria-hidden="true"[^>]*class="grid grid-cols-3 gap-3"/);
  });
});

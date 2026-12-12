import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import { MoreActionsButton } from './index.ts';

describe('MoreActionsButton', () => {
  it('renders a native button with menu ARIA attributes and a 36x36px minimum hit target', () => {
    const rendered = render(MoreActionsButton, {
      props: {
        label: 'More actions for Circles',
        onclick: vi.fn()
      }
    });

    expect(rendered.body).toContain('<button');
    expect(rendered.body).toContain('type="button"');
    expect(rendered.body).toContain('aria-label="More actions for Circles"');
    expect(rendered.body).toContain('aria-haspopup="menu"');
    expect(rendered.body).toContain('aria-expanded="false"');
    expect(rendered.body).toContain('size-9');
    expect(rendered.body).not.toContain('pointer-coarse:hidden');
  });

  it('reflects expanded state and merges caller classes', () => {
    const rendered = render(MoreActionsButton, {
      props: {
        label: 'More actions',
        expanded: true,
        class: 'absolute top-2 right-2 z-10',
        iconClass: 'size-5',
        onclick: vi.fn()
      }
    });

    expect(rendered.body).toContain('aria-expanded="true"');
    expect(rendered.body).toContain('top-2');
    expect(rendered.body).toContain('right-2');
    expect(rendered.body).toContain('z-10');
    expect(rendered.body).toContain('size-5');
  });
});

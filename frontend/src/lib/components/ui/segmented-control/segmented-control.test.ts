import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import SegmentedControl from './segmented-control.svelte';

describe('SegmentedControl', () => {
  const items = [
    { value: 'light', label: 'Light', controls: 'panel-light' },
    { value: 'dark', label: 'Dark', controls: 'panel-dark' }
  ];

  it('renders radiogroup and radio semantics when role="radiogroup"', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items,
        value: 'light',
        label: 'Appearance',
        role: 'radiogroup'
      }
    });

    expect(body).toContain('role="radiogroup"');
    expect(body).toContain('aria-label="Appearance"');
    expect(body).toContain('role="radio"');
    expect(body).toContain('aria-checked="true"');
    expect(body).toContain('aria-checked="false"');
    expect(body).not.toContain('role="tab"');
    expect(body).not.toContain('aria-selected=');
    expect(body).not.toContain('aria-controls=');
    expect(body).toContain('forced-colors:border-2');
  });

  it('renders tablist, tab, aria-selected, and optional aria-controls when role="tablist"', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items,
        value: 'dark',
        label: 'View mode',
        role: 'tablist'
      }
    });

    expect(body).toContain('role="tablist"');
    expect(body).toContain('aria-label="View mode"');
    expect(body).toContain('role="tab"');
    expect(body).toContain('aria-selected="true"');
    expect(body).toContain('aria-selected="false"');
    expect(body).toContain('aria-controls="panel-light"');
    expect(body).toContain('aria-controls="panel-dark"');
    expect(body).not.toContain('role="radio"');
    expect(body).not.toContain('aria-checked=');
  });
});

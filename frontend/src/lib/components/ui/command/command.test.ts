import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import * as Command from './index.ts';
import CommandHarness from './__fixtures__/CommandHarness.svelte';

describe('ui/command accessibility primitives', () => {
  it('exports Viewport and CommandViewport', () => {
    expect(Command.Viewport).toBeDefined();
    expect(Command.CommandViewport).toBe(Command.Viewport);
  });

  it('renders CommandPrimitive.Viewport inside Command.List with combobox label and listbox aria-label', () => {
    const { body } = render(CommandHarness, {
      props: {
        label: 'Search tracks, albums, artists, pages, or catalog',
        listLabel: 'Search results'
      }
    });

    expect(body).toContain('data-command-input-label');
    expect(body).toContain('Search tracks, albums, artists, pages, or catalog');
    expect(body).toContain('role="combobox"');
    expect(body).toContain('role="listbox"');
    expect(body).toContain('aria-label="Search results"');
    expect(body).toContain('data-slot="command-viewport"');
    expect(body).toContain('data-command-viewport');
    expect(body).toContain('role="option"');
  });

  it('does not inject a duplicate viewport when Command.List uses a custom child snippet', () => {
    const { body } = render(CommandHarness, {
      props: { useCustomChild: true }
    });

    const viewports = body.match(/data-command-viewport/g) ?? [];
    expect(viewports).toHaveLength(1);
    expect(body).toContain('data-custom-list');
  });
});

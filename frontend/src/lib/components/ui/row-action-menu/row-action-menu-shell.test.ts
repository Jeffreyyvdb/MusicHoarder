import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { compile } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

import QueueRowMenu from '#lib/components/file-browser/now-playing/QueueRowMenu.svelte';

describe('RowActionMenuShell', () => {
  it('compiles client output that only reads groups inside mounted menu and sheet branches', () => {
    const source = readFileSync(resolve(import.meta.dirname, 'RowActionMenuShell.svelte'), 'utf8');
    const { js } = compile(source, { generate: 'client', filename: 'RowActionMenuShell.svelte' });
    const groupReads = js.code.match(/\$\$props\.groups/g) ?? [];

    expect(groupReads).toHaveLength(2);
    expect(js.code).not.toContain('$.rest_props');
  });

  it('keeps QueueRowMenu trigger attributes and accessible label intact', () => {
    const { body } = render(QueueRowMenu, {
      props: {
        song: {
          id: 1,
          title: 'Wait',
          artist: 'M83',
          album: 'Hurry Up, We’re Dreaming',
          coverUrl: null,
          streamUrl: '/api/mh/songs/1/stream'
        },
        pos: 2,
        section: { start: 0, end: 5 },
        onmove: vi.fn(),
        onremove: vi.fn()
      }
    });

    expect(body).toContain('data-slot="button"');
    expect(body).toContain('data-queue-menu="2"');
    expect(body).toContain('data-drag-ignore=""');
    expect(body).toContain('aria-label="Actions for Wait"');
    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).not.toContain('Move up');
  });

  it('wires resting trigger keyboard handling (ArrowDown, ArrowUp, Escape) and triggerRef focus handoff to LazyDropdownMenu', () => {
    const source = readFileSync(resolve(import.meta.dirname, 'RowActionMenuShell.svelte'), 'utf8');

    expect(source).toContain('handleMenuTriggerKeyDown');
    expect(source).toContain('isElementFocused(restingTriggerEl)');
    expect(source).toContain('bind:triggerRef={dropdownTriggerRef}');
    expect(source).toContain('{initialFocusTarget}');
    expect(source).toContain('focusElement(dropdownTriggerRef)');
  });
});

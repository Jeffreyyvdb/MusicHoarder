import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { compile } from 'svelte/compiler';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import { Play } from '@lucide/svelte';

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

import CatalogTrackMenu from '#lib/components/catalog/CatalogTrackMenu.svelte';
import QueueRowMenu from '#lib/components/file-browser/now-playing/QueueRowMenu.svelte';
import { RowActionMenuShell, type RowAction } from './index.ts';

describe('RowActionMenuShell', () => {
  it('renders a plain resting trigger with inline ellipsis SVG without mounting menus or sheets', () => {
    const groups: RowAction[][] = [[{ label: 'Play', icon: Play, run: vi.fn() }]];

    const { body } = render(RowActionMenuShell, {
      props: {
        groups,
        triggerLabel: 'More for Midnight City',
        triggerClass: 'opacity-0 group-hover:opacity-100',
        sheetTitle: 'Midnight City',
        sheetDescription: 'M83 · Hurry Up, We’re Dreaming'
      }
    });

    expect(body).toContain('<button');
    expect(body).toContain('type="button"');
    expect(body).toContain('data-slot="button"');
    expect(body).toContain('aria-label="More for Midnight City"');
    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('opacity-0 group-hover:opacity-100');
    expect(body).toContain('<svg');
    expect(body).toContain('<circle cx="12" cy="12" r="1"');
    expect(body).not.toContain('data-slot="dropdown-menu-content"');
    expect(body).not.toContain('Play');
    expect(body).not.toContain('Cancel');
  });

  it('compiles client output that only reads groups inside mounted menu and sheet branches', () => {
    const source = readFileSync(resolve(import.meta.dirname, 'RowActionMenuShell.svelte'), 'utf8');
    const { js } = compile(source, { generate: 'client', filename: 'RowActionMenuShell.svelte' });
    const groupReads = js.code.match(/\$\$props\.groups/g) ?? [];

    expect(groupReads).toHaveLength(2);
    expect(js.code).not.toContain('$.rest_props');
  });

  it('forwards triggerProps to the resting button', () => {
    const { body } = render(RowActionMenuShell, {
      props: {
        groups: [],
        triggerLabel: 'Actions for Intro',
        triggerProps: { 'data-queue-menu': 3, 'data-drag-ignore': '' },
        sheetTitle: 'Intro',
        sheetDescription: 'M83',
        nested: true
      }
    });

    expect(body).toContain('data-queue-menu="3"');
    expect(body).toContain('data-drag-ignore=""');
    expect(body).toContain('aria-label="Actions for Intro"');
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

  it('renders CatalogTrackMenu with the shared plain resting trigger', () => {
    const { body } = render(CatalogTrackMenu, {
      props: {
        track: {
          deezerId: '42',
          title: 'Outro',
          artist: 'M83',
          album: 'Hurry Up, We’re Dreaming',
          durationMs: 247000,
          explicit: false,
          coverUrl: null,
          hasPreview: true,
          wishlistStatus: null
        },
        entry: {
          id: -42,
          title: 'Outro',
          artist: 'M83',
          album: 'Hurry Up, We’re Dreaming',
          coverUrl: null,
          streamUrl: '/api/mh/api/catalog/full/42'
        },
        onplay: vi.fn()
      }
    });

    expect(body).toContain('data-slot="button"');
    expect(body).toContain('aria-label="More for Outro"');
    expect(body).toContain('aria-haspopup="menu"');
    expect(body).toContain('aria-expanded="false"');
    expect(body).toContain('<circle cx="12" cy="12" r="1"');
    expect(body).not.toContain('Add to queue');
  });

  it('keeps all three row menu components free of duplicated shells and local IsMobile instances', () => {
    const root = resolve(import.meta.dirname, '../..');
    const files = [
      resolve(root, 'v2/TrackRowMenu.svelte'),
      resolve(root, 'file-browser/now-playing/QueueRowMenu.svelte'),
      resolve(root, 'catalog/CatalogTrackMenu.svelte')
    ];

    for (const file of files) {
      const source = readFileSync(file, 'utf8');
      expect(source).toContain('RowActionMenuShell');
      expect(source).not.toContain('IsMobile');
      expect(source).not.toContain('DropdownMenu');
      expect(source).not.toContain('BottomSheet');
    }
  });
});

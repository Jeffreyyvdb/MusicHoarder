import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import SectionTabsV2 from '#lib/components/v2/SectionTabsV2.svelte';
import { SegmentedControl, segmentedPanelId, segmentedTabId, tabpanelProps } from './index.ts';

describe('SegmentedControl', () => {
  const items = [
    { value: 'light', label: 'Light', controls: 'panel-light' },
    { value: 'dark', label: 'Dark', controls: 'panel-dark' }
  ];

  const plainItems = [
    { value: 'details', label: 'Details' },
    { value: 'fingerprint', label: 'Fingerprint' },
    { value: 'enrichment', label: 'Enrichment' }
  ];

  it('generates deterministic tab and tabpanel IDs via helpers', () => {
    expect(segmentedTabId('song-info', 'details')).toBe('song-info-tab-details');
    expect(segmentedPanelId('song-info', 'details')).toBe('song-info-panel-details');
    expect(tabpanelProps('song-info', 'details')).toEqual({
      role: 'tabpanel',
      id: 'song-info-panel-details',
      'aria-labelledby': 'song-info-tab-details'
    });
  });

  it('renders radiogroup and radio semantics when role="radiogroup"', () => {
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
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
    expect(body).not.toContain(' id="');
    expect(body).toContain('forced-colors:border-2');
    expect(errorSpy).not.toHaveBeenCalled();
  });

  it('renders tablist, tab, aria-selected, and optional aria-controls when role="tablist"', () => {
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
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
    expect(errorSpy).not.toHaveBeenCalled();
  });

  it('emits deterministic tab IDs and active-only aria-controls matching tabpanelProps when idPrefix is set', () => {
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    const prefix = 'song-info';
    const panel = tabpanelProps(prefix, 'fingerprint');
    const { body } = render(SegmentedControl, {
      props: {
        items: plainItems,
        value: 'fingerprint',
        label: 'Song information',
        role: 'tablist',
        idPrefix: prefix
      }
    });

    expect(body).toContain(`id="${segmentedTabId(prefix, 'details')}"`);
    expect(body).toContain(`id="${panel['aria-labelledby']}"`);
    expect(body).toContain(`id="${segmentedTabId(prefix, 'enrichment')}"`);
    expect(body).toContain(`aria-controls="${panel.id}"`);
    expect(body).not.toContain(`aria-controls="${segmentedPanelId(prefix, 'details')}"`);
    expect(body).not.toContain(`aria-controls="${segmentedPanelId(prefix, 'enrichment')}"`);
    expect(errorSpy).not.toHaveBeenCalled();
  });

  it('honors explicit item.id overrides on role="tab" buttons', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items: [
          { value: 'a', label: 'A', id: 'custom-tab-a' },
          { value: 'b', label: 'B' }
        ],
        value: 'a',
        label: 'Custom IDs',
        role: 'tablist',
        idPrefix: 'custom'
      }
    });

    expect(body).toContain('id="custom-tab-a"');
    expect(body).toContain('id="custom-tab-b"');
  });

  it('emits fallback tab IDs and logs a dev error when role="tablist" omits idPrefix and controls', () => {
    const errorSpy = vi.spyOn(console, 'error').mockImplementation(() => {});
    const { body } = render(SegmentedControl, {
      props: {
        items: plainItems,
        value: 'details',
        label: 'Unwired tabs',
        role: 'tablist'
      }
    });

    const ids = [...body.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]);
    expect(ids).toHaveLength(3);
    expect(new Set(ids).size).toBe(3);
    expect(ids.every((id) => id.includes('-tab-'))).toBe(true);
    expect(body).not.toContain('aria-controls=');
    expect(errorSpy).toHaveBeenCalledTimes(1);
    expect(errorSpy.mock.calls[0]?.[0]).toContain('Unwired tabs');
    expect(errorSpy.mock.calls[0]?.[0]).toContain('idPrefix');
  });

  it('matches SectionTabsV2 tab IDs and active aria-controls when idPrefix is forwarded', () => {
    const prefix = 'settings-sections';
    const panel = tabpanelProps(prefix, 'audio');
    const { body } = render(SectionTabsV2, {
      props: {
        tabs: [
          { id: 'general', label: 'General' },
          { id: 'audio', label: 'Audio' }
        ],
        active: 'audio',
        label: 'Settings sections',
        idPrefix: prefix,
        onselect: () => {}
      }
    });

    expect(body).toContain('role="tablist"');
    expect(body).toContain(`id="${segmentedTabId(prefix, 'general')}"`);
    expect(body).toContain(`id="${panel['aria-labelledby']}"`);
    expect(body).toContain(`aria-controls="${panel.id}"`);
    expect(body).not.toContain(`aria-controls="${segmentedPanelId(prefix, 'general')}"`);
  });
});

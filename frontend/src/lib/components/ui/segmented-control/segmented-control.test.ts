import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { SegmentedControl, segmentedPanelId, segmentedTabId, tabpanelProps } from './index.ts';

describe('SegmentedControl', () => {
  const plainItems = [
    { value: 'details', label: 'Details' },
    { value: 'fingerprint', label: 'Fingerprint' },
    { value: 'enrichment', label: 'Enrichment' }
  ];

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
});

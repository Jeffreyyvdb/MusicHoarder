import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { resolveSegmentedKeyTarget } from './ids.ts';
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

  it('applies aria-labelledby instead of aria-label when labelledBy is provided', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items: plainItems,
        value: 'details',
        labelledBy: 'section-heading',
        role: 'radiogroup'
      }
    });

    expect(body).toContain('role="radiogroup"');
    expect(body).toContain('aria-labelledby="section-heading"');
    expect(body).not.toContain('aria-label=');
  });

  it('sets roving tabindex and uses focus-ring without stripping native outlines', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items: plainItems,
        value: 'fingerprint',
        label: 'View',
        role: 'radiogroup'
      }
    });

    const buttons = [...body.matchAll(/<button\b[^>]*>/g)].map((m) => m[0]);
    expect(buttons).toHaveLength(3);
    expect(buttons[0]).toContain('role="radio"');
    expect(buttons[0]).toContain('aria-checked="false"');
    expect(buttons[0]).toContain('tabindex="-1"');
    expect(buttons[1]).toContain('aria-checked="true"');
    expect(buttons[1]).toContain('tabindex="0"');
    expect(buttons[2]).toContain('aria-checked="false"');
    expect(buttons[2]).toContain('tabindex="-1"');

    for (const button of buttons) {
      expect(button).toContain('focus-ring');
    }
    expect(body).not.toContain('focus-visible:outline-hidden');
    expect(body).not.toContain('focus-visible:outline-none');
    expect(body).toContain('bg-segmented-thumb');
    expect(body).toContain('border-segmented-thumb-border');
    expect(body).toContain('forced-colors:border-2 forced-colors:border-[CanvasText]');
  });

  it('sets aria-disabled and disables all segment buttons when disabled is true', () => {
    const { body } = render(SegmentedControl, {
      props: {
        items: plainItems,
        value: 'details',
        labelledBy: 'section-heading',
        role: 'radiogroup',
        disabled: true
      }
    });

    expect(body).toContain('aria-disabled="true"');
    const buttons = [...body.matchAll(/<button\b[^>]*>/g)].map((m) => m[0]);
    expect(buttons).toHaveLength(3);
    for (const button of buttons) {
      expect(button).toMatch(/\bdisabled(?:="")?\b/);
    }
  });

  it('resolves arrow, Home, and End navigation and ignores keys when disabled', () => {
    expect(resolveSegmentedKeyTarget('ArrowRight', 0, plainItems)).toBe(1);
    expect(resolveSegmentedKeyTarget('ArrowDown', 1, plainItems)).toBe(2);
    expect(resolveSegmentedKeyTarget('ArrowRight', 2, plainItems)).toBe(0);
    expect(resolveSegmentedKeyTarget('ArrowLeft', 0, plainItems)).toBe(2);
    expect(resolveSegmentedKeyTarget('ArrowUp', 2, plainItems)).toBe(1);
    expect(resolveSegmentedKeyTarget('Home', 2, plainItems)).toBe(0);
    expect(resolveSegmentedKeyTarget('End', 0, plainItems)).toBe(2);

    const withDisabledItem = [
      { value: 'a', label: 'A' },
      { value: 'b', label: 'B', disabled: true },
      { value: 'c', label: 'C' }
    ];
    expect(resolveSegmentedKeyTarget('ArrowRight', 0, withDisabledItem)).toBe(2);
    expect(resolveSegmentedKeyTarget('ArrowLeft', 2, withDisabledItem)).toBe(0);

    for (const key of ['ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End']) {
      expect(resolveSegmentedKeyTarget(key, 0, plainItems, true)).toBe(-1);
    }
  });
});

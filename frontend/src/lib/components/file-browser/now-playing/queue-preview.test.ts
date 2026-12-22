import { describe, expect, it, vi } from 'vitest';
import { buildQueuePreview, type QueuePreviewSourceEntry } from './queue-preview.ts';

function makeEntries(count: number): QueuePreviewSourceEntry[] {
  return Array.from({ length: count }, (_, i) => ({
    id: 100 + i,
    title: `Track ${i + 1}`,
    artist: `Artist ${i + 1}`
  }));
}

describe('buildQueuePreview', () => {
  it('limits upcoming entries to 5 on wide screens', () => {
    const onSelect = vi.fn();
    const preview = buildQueuePreview({
      enabled: true,
      wide: true,
      upNext: makeEntries(8),
      onSelect
    });

    expect(preview).toHaveLength(5);
    expect(preview.map((e) => e.id)).toEqual([100, 101, 102, 103, 104]);
  });

  it('limits upcoming entries to 3 on narrow screens', () => {
    const onSelect = vi.fn();
    const preview = buildQueuePreview({
      enabled: true,
      wide: false,
      upNext: makeEntries(8),
      onSelect
    });

    expect(preview).toHaveLength(3);
    expect(preview.map((e) => e.id)).toEqual([100, 101, 102]);
  });

  it('returns an empty array when disabled or when upNext is empty', () => {
    const onSelect = vi.fn();
    expect(
      buildQueuePreview({
        enabled: false,
        wide: true,
        upNext: makeEntries(5),
        onSelect
      })
    ).toEqual([]);

    expect(
      buildQueuePreview({
        enabled: true,
        wide: true,
        upNext: [],
        onSelect
      })
    ).toEqual([]);
  });

  it('omits durationSeconds when durationOf is not provided and attaches it when provided', () => {
    const withoutDuration = buildQueuePreview({
      enabled: true,
      wide: false,
      upNext: makeEntries(2),
      onSelect: vi.fn()
    });
    expect('durationSeconds' in withoutDuration[0]).toBe(false);

    const durations = new Map<number, number | null>([
      [100, 215],
      [101, null]
    ]);
    const withDuration = buildQueuePreview({
      enabled: true,
      wide: false,
      upNext: makeEntries(3),
      durationOf: (id) => durations.get(id),
      onSelect: vi.fn()
    });
    expect(withDuration.map((e) => e.durationSeconds)).toEqual([215, null, undefined]);
  });

  it('forwards each entry index to onSelect', () => {
    const onSelect = vi.fn();
    const preview = buildQueuePreview({
      enabled: true,
      wide: true,
      upNext: makeEntries(4),
      onSelect
    });

    preview[0].onSelect();
    preview[2].onSelect();
    preview[3].onSelect();

    expect(onSelect.mock.calls).toEqual([[0], [2], [3]]);
  });
});

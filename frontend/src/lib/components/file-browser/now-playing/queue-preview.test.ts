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

  it('wraps into repeatLoop when upNext runs short on wide and narrow viewports', () => {
    const onSelect = vi.fn();
    const onSelectRepeatLoop = vi.fn();
    const upNext = makeEntries(2);
    const repeatLoop: QueuePreviewSourceEntry[] = [
      { id: 1, title: 'Loop 1', artist: 'Artist A' },
      { id: 2, title: 'Loop 2', artist: 'Artist B' },
      { id: 3, title: 'Loop 3', artist: 'Artist C' },
      { id: 4, title: 'Loop 4', artist: 'Artist D' }
    ];

    const widePreview = buildQueuePreview({
      enabled: true,
      wide: true,
      upNext,
      repeatLoop,
      durationOf: (id) => id * 10,
      onSelect,
      onSelectRepeatLoop
    });

    expect(widePreview.map((e) => e.id)).toEqual([100, 101, 1, 2, 3]);
    expect(widePreview.map((e) => e.durationSeconds)).toEqual([1000, 1010, 10, 20, 30]);

    widePreview[1].onSelect();
    widePreview[2].onSelect();
    widePreview[4].onSelect();
    expect(onSelect.mock.calls).toEqual([[1]]);
    expect(onSelectRepeatLoop.mock.calls).toEqual([[0], [2]]);

    const narrowPreview = buildQueuePreview({
      enabled: true,
      wide: false,
      upNext,
      repeatLoop,
      onSelect,
      onSelectRepeatLoop
    });
    expect(narrowPreview.map((e) => e.id)).toEqual([100, 101, 1]);
  });

  it('fills from repeatLoop when upNext is empty on the last track under Repeat All', () => {
    const onSelect = vi.fn();
    const onSelectRepeatLoop = vi.fn();
    const repeatLoop = makeEntries(6);

    const preview = buildQueuePreview({
      enabled: true,
      wide: true,
      upNext: [],
      repeatLoop,
      onSelect,
      onSelectRepeatLoop
    });

    expect(preview.map((e) => e.id)).toEqual([100, 101, 102, 103, 104]);
    preview[0].onSelect();
    preview[4].onSelect();
    expect(onSelect).not.toHaveBeenCalled();
    expect(onSelectRepeatLoop.mock.calls).toEqual([[0], [4]]);
  });

  it('returns an empty list when disabled', () => {
    const preview = buildQueuePreview({
      enabled: false,
      wide: true,
      upNext: makeEntries(2),
      repeatLoop: makeEntries(2),
      onSelect: vi.fn(),
      onSelectRepeatLoop: vi.fn()
    });
    expect(preview).toEqual([]);
  });
});

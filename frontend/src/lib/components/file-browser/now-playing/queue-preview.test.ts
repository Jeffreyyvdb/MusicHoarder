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
});

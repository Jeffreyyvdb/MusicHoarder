import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { OriginMatrix } from '#lib/review-helpers.ts';
import OriginMatrixView from './OriginMatrixView.svelte';

describe('OriginMatrixView', () => {
  const matrix: OriginMatrix = {
    columns: [
      { key: 'embedded', label: 'Embedded', color: '#888888', isEmbedded: true },
      { key: 'spotify', label: 'Spotify', color: '#1db954', isEmbedded: false }
    ],
    rows: [
      {
        field: 'title',
        label: 'Title',
        missing: false,
        cells: [
          { value: 'Old Title', winning: false, pct: null },
          { value: 'Winning Title', winning: true, pct: 98 }
        ]
      }
    ]
  };

  it('marks provider color dots aria-hidden and adds non-color cues and sr-only text to winning cells', () => {
    const { body } = render(OriginMatrixView, { props: { matrix } });

    expect(body).toContain('style="background: #1db954" aria-hidden="true"');
    expect(body).toContain('Selected');
    expect(body).toContain('<span class="sr-only">Selected value</span>');
    expect(body).toContain('forced-colors:border-2');
    expect(body).toContain('98%');
    // Only one winning cell should render the sr-only winner label
    expect(body.match(/Selected value/g)).toHaveLength(1);
  });
});

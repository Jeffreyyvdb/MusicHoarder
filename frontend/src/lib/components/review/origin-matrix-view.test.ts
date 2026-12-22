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

  it('exposes a single focusable scroll region with a visually hidden caption and header scopes', () => {
    const { body } = render(OriginMatrixView, { props: { matrix } });

    expect(body.match(/overflow-x-auto/g)).toHaveLength(1);
    const labelledBy = body.match(/data-slot="table-container"[^>]*aria-labelledby="([^"]+)"/)?.[1];
    expect(labelledBy).toBeTruthy();
    expect(body).toContain('role="region"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('data-scroll-x');
    expect(body).toContain('border-border');
    expect(body).toContain('rounded-lg');
    expect(body).toMatch(
      new RegExp(
        `<caption[^>]*id="${labelledBy}"[^>]*class="[^"]*sr-only[^"]*"[^>]*>(?:<!---->)?Provider origin matrix`
      )
    );
    expect(body.match(/scope="col"/g)).toHaveLength(3);
    expect(body.match(/scope="row"/g)).toHaveLength(1);
  });

  it('renders empty cells with an aria-hidden middle dot and sr-only No value text', () => {
    const emptyMatrix: OriginMatrix = {
      columns: matrix.columns,
      rows: [
        {
          field: 'genre',
          label: 'Genre',
          missing: true,
          cells: [
            { value: null, winning: false, pct: null },
            { value: 'Electronic', winning: true, pct: 100 }
          ]
        }
      ]
    };

    const { body } = render(OriginMatrixView, { props: { matrix: emptyMatrix } });

    expect(body).toContain('<span aria-hidden="true">·</span>');
    expect(body).toContain('<span class="sr-only">No value</span>');
    expect(body).not.toContain('aria-label="No value"');
  });
});

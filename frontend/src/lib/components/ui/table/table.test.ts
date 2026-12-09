import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import BeforeAfterView from '#lib/components/review/BeforeAfterView.svelte';
import type { BeforeAfterRow } from '#lib/review-helpers.ts';
import * as Table from './index.ts';

const SRC = join(import.meta.dirname, '..', '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

const textSnippet = (text: string) => createRawSnippet(() => ({ render: () => text }));

describe('shared Table primitives', () => {
  it('renders a static focusable scroll region with data-scroll-x and focus-visible outline', () => {
    const { body } = render(Table.Root, {
      props: {
        label: 'Track summary',
        containerClass: 'rounded-lg border',
        children: textSnippet('<tbody><tr><td>Row</td></tr></tbody>')
      }
    });

    expect(body).toContain('data-slot="table-container"');
    expect(body).toContain('data-scroll-x');
    expect(body).toContain('role="region"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('aria-label="Track summary"');
    expect(body).not.toContain('aria-labelledby=');
    expect(body).toContain('focus-visible:outline-2');
    expect(body).toContain('focus-visible:-outline-offset-2');
    expect(body).toContain('focus-visible:outline-ring');
    expect(body).toContain('rounded-lg border');
  });

  it('prefers labelledBy over label when provided', () => {
    const { body } = render(Table.Root, {
      props: {
        label: 'Fallback label',
        labelledBy: 'external-heading',
        children: textSnippet('<tbody><tr><td>Row</td></tr></tbody>')
      }
    });

    expect(body).toContain('aria-labelledby="external-heading"');
    expect(body).not.toContain('aria-label=');
  });

  it('defaults Table.Head scope to col and honors explicit scope overrides', () => {
    const defaultHead = render(Table.Head, { props: { children: textSnippet('Column') } }).body;
    expect(defaultHead).toContain('<th ');
    expect(defaultHead).toContain('scope="col"');

    const rowHead = render(Table.Head, {
      props: { scope: 'row', children: textSnippet('Row header') }
    }).body;
    expect(rowHead).toContain('scope="row"');
  });

  it('supports visuallyHidden on Table.Caption', () => {
    const visible = render(Table.Caption, { props: { children: textSnippet('Visible') } }).body;
    expect(visible).not.toContain('sr-only');
    expect(visible).toContain('text-muted-foreground');

    const hidden = render(Table.Caption, {
      props: { visuallyHidden: true, children: textSnippet('Hidden') }
    }).body;
    expect(hidden).toContain('sr-only');
  });
});

describe('BeforeAfterView table accessibility', () => {
  const rows: BeforeAfterRow[] = [
    {
      key: 'title',
      label: 'Title',
      embedded: 'Old Title',
      sourceLabel: 'Spotify',
      sourceColor: '#1db954',
      sourcePct: 98
    }
  ];

  it('exposes a focusable region named by a visually hidden caption with column and row scopes', () => {
    const { body } = render(BeforeAfterView, {
      props: {
        rows,
        values: { title: 'New Title' },
        readonly: true,
        fromFolder: '/music/incoming',
        fileName: 'track.flac',
        fromMeta: 'FLAC',
        destinationPath: '/music/Artist/Album/track.flac',
        destFormat: 'FLAC',
        onset: () => {},
        oncopy: () => {}
      }
    });

    const labelledBy = body.match(/data-slot="table-container"[^>]*aria-labelledby="([^"]+)"/)?.[1];
    expect(labelledBy).toBeTruthy();
    expect(body).toContain(`id="${labelledBy}"`);
    expect(body).toMatch(
      new RegExp(
        `<caption[^>]*id="${labelledBy}"[^>]*class="[^"]*sr-only[^"]*"[^>]*>(?:<!---->)?Tag comparison`
      )
    );
    expect(body).toContain('role="region"');
    expect(body).toContain('tabindex="0"');
    expect(body).toContain('data-scroll-x');
    expect(body.match(/scope="col"/g)).toHaveLength(4);
    expect(body.match(/scope="row"/g)).toHaveLength(1);
  });
});

describe('Grader Trial and QualityDetail table structure', () => {
  it('migrates both Grader Trial tables to Table.Root with captions and row headers', () => {
    const source = readSrc('routes/(app)/grader-trial/+page.svelte');
    expect(source).not.toContain('<table');
    expect(source.match(/<Table\.Root\b/g)).toHaveLength(2);
    expect(source.match(/<Table\.Caption\s+visuallyHidden/g)).toHaveLength(2);
    expect(source.match(/<Table\.Head[^>]*scope="row"/g)).toHaveLength(2);
  });

  it('does not wrap QualityDetail dossier tables in a redundant overflow-x-auto container', () => {
    const source = readSrc('lib/components/quality/QualityDetail.svelte');
    const dossierSection = source.slice(
      source.indexOf('Provenance dossier'),
      source.indexOf('<OriginMatrixView')
    );
    expect(dossierSection).not.toContain('overflow-x-auto');
    expect(dossierSection).not.toContain('data-scroll-x');
  });
});

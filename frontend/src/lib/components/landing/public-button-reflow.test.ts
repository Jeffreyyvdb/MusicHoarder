import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import PublicButton from './PublicButton.svelte';

const SRC = join(import.meta.dirname, '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

const labelSnippet = createRawSnippet(() => ({
  render: () => '<span>Accept invite</span>'
}));

function extractClassTokens(html: string): string[] {
  const match = html.match(/class="([^"]*)"/);
  expect(match).not.toBeNull();
  return match![1].split(/\s+/).filter(Boolean);
}

describe('PublicButton reflow and resize-text defaults', () => {
  it('defaults to whitespace-normal and text-center instead of whitespace-nowrap', () => {
    for (const size of ['default', 'sm', 'pill'] as const) {
      const { body } = render(PublicButton, {
        props: { size, children: labelSnippet }
      });
      const tokens = extractClassTokens(body);

      expect(tokens).toContain('whitespace-normal');
      expect(tokens).toContain('text-center');
      expect(tokens).toContain('max-w-full');
      expect(tokens).not.toContain('whitespace-nowrap');
    }
  });

  it('respects caller-supplied whitespace-nowrap without emitting whitespace-normal', () => {
    const { body } = render(PublicButton, {
      props: {
        size: 'sm',
        class: 'whitespace-nowrap',
        children: labelSnippet
      }
    });
    const tokens = extractClassTokens(body);

    expect(tokens).toContain('whitespace-nowrap');
    expect(tokens).not.toContain('whitespace-normal');
  });

  it('uses min-h-* with h-auto and vertical padding across all sizes instead of fixed heights', () => {
    const expectedBySize = {
      default: { minH: 'min-h-8', fixedH: 'h-8', py: 'py-1' },
      sm: { minH: 'min-h-7', fixedH: 'h-7', py: 'py-1' },
      pill: { minH: 'min-h-11', fixedH: 'h-11', py: 'py-2' }
    } as const;

    for (const [size, expected] of Object.entries(expectedBySize) as Array<
      [keyof typeof expectedBySize, (typeof expectedBySize)[keyof typeof expectedBySize]]
    >) {
      const { body } = render(PublicButton, {
        props: { size, children: labelSnippet }
      });
      const tokens = extractClassTokens(body);

      expect(tokens).toContain(expected.minH);
      expect(tokens).toContain('h-auto');
      expect(tokens).toContain(expected.py);
      expect(tokens).not.toContain(expected.fixedH);
    }
  });

  it('skips default min-h-* and py-* when callers supply their own sizing utilities', () => {
    const { body } = render(PublicButton, {
      props: {
        size: 'default',
        class: 'min-h-[50px] h-auto px-5 py-2.5',
        children: labelSnippet
      }
    });
    const tokens = extractClassTokens(body);

    expect(tokens).toContain('min-h-[50px]');
    expect(tokens).toContain('py-2.5');
    expect(tokens).not.toContain('min-h-8');
    expect(tokens).not.toContain('py-1');
  });
});

describe('public route CTA reflow contracts', () => {
  it('invite route uses reflow-safe min-h sizing without fixed h-[50px] or md:h-10', () => {
    const source = readSrc('routes/invite/[token]/+page.svelte');

    expect(source).toContain('min-h-[50px]');
    expect(source).toContain('h-auto');
    expect(source).toContain('py-2.5');
    expect(source).toContain('md:min-h-10');
    expect(source).not.toMatch(/(?:^|[\s'"`])h-\[50px\]/);
    expect(source).not.toMatch(/\bmd:h-10\b/);
  });

  it('global error route uses reflow-safe min-h sizing and wraps the About/Contact row', () => {
    const source = readSrc('routes/+error.svelte');

    expect(source).toContain('min-h-[50px]');
    expect(source).toContain('h-auto');
    expect(source).toContain('py-2.5');
    expect(source).toContain('md:min-h-9');
    expect(source).toContain('flex flex-wrap gap-3');
    expect(source).not.toMatch(/(?:^|[\s'"`])h-\[50px\]/);
    expect(source).not.toMatch(/\bmd:h-9\b/);
  });

  it('login route uses md:min-h-10 and inherits wrapping on desktop instead of locking md:h-10 md:whitespace-nowrap', () => {
    const source = readSrc('routes/login/+page.svelte');

    expect(source).toContain('min-h-[50px]');
    expect(source).toContain('md:min-h-10');
    expect(source).not.toMatch(/\bmd:whitespace-nowrap\b/);
    expect(source).not.toMatch(/md:h-10\s+md:min-h-0\s+md:py-0/);
  });
});

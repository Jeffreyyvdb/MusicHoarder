import { describe, expect, it } from 'vitest';
import { absoluteUrl, renderProseMarkdown } from './render-markdown';
import { prosePages } from './prose-pages';
import type { ProsePage } from './types';

const SITE = 'https://musichoarder.app';

const sample: ProsePage = {
  path: '/sample',
  title: 'Sample',
  description: 'A short summary.',
  updated: '2026-08-21',
  sections: [
    {
      heading: 'First',
      blocks: [
        { kind: 'paragraph', text: 'A paragraph.' },
        { kind: 'list', items: ['one', 'two'] },
        {
          kind: 'links',
          items: [
            { label: 'Internal', href: '/contact', note: 'relative' },
            { label: 'External', href: 'https://example.com' }
          ]
        }
      ]
    }
  ]
};

describe('renderProseMarkdown', () => {
  it('serializes headings, prose, lists, and links', () => {
    expect(renderProseMarkdown(sample, SITE)).toBe(
      [
        '# Sample',
        '',
        '> A short summary.',
        '',
        '## First',
        '',
        'A paragraph.',
        '',
        '- one',
        '- two',
        '',
        `- [Internal](${SITE}/contact): relative`,
        '- [External](https://example.com)',
        '',
        '_Last updated: 2026-08-21._',
        ''
      ].join('\n')
    );
  });
});

describe('absoluteUrl', () => {
  it('expands site-relative links and leaves absolute ones untouched', () => {
    expect(absoluteUrl('/about', SITE)).toBe(`${SITE}/about`);
    expect(absoluteUrl('/about', `${SITE}/`)).toBe(`${SITE}/about`);
    expect(absoluteUrl('https://github.com/x', SITE)).toBe('https://github.com/x');
  });
});

describe('trust anchor pages', () => {
  it('gives the delete-account page what Google Play asks of it', () => {
    const page = prosePages.find((candidate) => candidate.path === '/delete-account');
    const markdown = renderProseMarkdown(page!, SITE);
    // The app name as listed, the steps, a private channel, the deadline, and what is kept.
    expect(markdown).toContain('MusicHoarder');
    expect(markdown).toContain('## How to ask');
    expect(markdown).toContain('mailto:');
    expect(markdown).toContain('within 30 days');
    expect(markdown).toContain('## What is deleted');
    expect(markdown).toContain('## What may be kept');
    expect(markdown).toContain('## Self-hosted instances');
  });

  it('says the terms are a draft before anything else', () => {
    const page = prosePages.find((candidate) => candidate.path === '/terms');
    const markdown = renderProseMarkdown(page!, SITE);
    expect(page!.title).toContain('draft');
    expect(markdown.indexOf('not legal advice')).toBeGreaterThan(-1);
    expect(markdown.indexOf('not legal advice')).toBeLessThan(markdown.indexOf('## Your account'));
  });

  it('links the delete-account page from privacy and contact', () => {
    for (const path of ['/privacy', '/contact']) {
      const page = prosePages.find((candidate) => candidate.path === path);
      expect(renderProseMarkdown(page!, SITE), path).toContain(`${SITE}/delete-account`);
    }
  });
});

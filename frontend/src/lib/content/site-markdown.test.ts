import { describe, expect, it } from 'vitest';
import { prosePages } from './prose-pages';
import { canonicalizePath, isMarkdownUrl, markdownFor, markdownSiblingPath } from './site-markdown';

const SITE = 'https://musichoarder.app';

describe('canonicalizePath', () => {
  it('strips trailing slashes and the .md extension', () => {
    expect(canonicalizePath('/about')).toBe('/about');
    expect(canonicalizePath('/about/')).toBe('/about');
    expect(canonicalizePath('/about.md')).toBe('/about');
    expect(canonicalizePath('/about.md/')).toBe('/about');
  });

  it('maps the root and its /index.md sibling to /', () => {
    expect(canonicalizePath('/')).toBe('/');
    expect(canonicalizePath('/index.md')).toBe('/');
  });
});

describe('isMarkdownUrl', () => {
  it('detects the explicit .md sibling', () => {
    expect(isMarkdownUrl('/about.md')).toBe(true);
    expect(isMarkdownUrl('/about.md/')).toBe(true);
    expect(isMarkdownUrl('/about')).toBe(false);
    expect(isMarkdownUrl('/')).toBe(false);
  });
});

describe('markdownFor', () => {
  it('serves a body for every negotiable path, by canonical and .md URL alike', () => {
    for (const path of ['/', ...prosePages.map((page) => page.path)]) {
      expect(markdownFor(path, SITE), path).toBeTruthy();
      expect(markdownFor(markdownSiblingPath(path), SITE), path).toBe(markdownFor(path, SITE));
    }
  });

  it('returns null for anything else, which is what keeps the 406 off the API proxy', () => {
    expect(markdownFor('/api/mh/songs', SITE)).toBeNull();
    expect(markdownFor('/library', SITE)).toBeNull();
    expect(markdownFor('/nope', SITE)).toBeNull();
    expect(markdownFor('/pricing.md', SITE)).toBeNull();
  });
});

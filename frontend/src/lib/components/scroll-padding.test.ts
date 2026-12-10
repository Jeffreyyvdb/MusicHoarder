import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

describe('scroll-padding tokens (WCAG 2.4.11 / Technique C43)', () => {
  it('app.css scopes vertical ScrollArea scroll-padding-top and scroll-padding-bottom to content viewports', () => {
    const css = readSrc('app.css');

    // All vertical ScrollAreas inside [data-mh-content] or [data-mh-back-preview] (including
    // data-mh-no-clearance) clear PageToolbarV2 + optional sticky sub-header + 8px focus buffer.
    expect(css).toMatch(
      /:is\(\[data-mh-content\],\s*\[data-mh-back-preview\]\)\s+\[data-slot='scroll-area'\]:not\(\[data-orientation='horizontal'\]\)\s+>\s+\.cn-scroll-area-viewport\s*\{[^}]*scroll-padding-top:\s*calc\(var\(--mh-navbar-h,\s*0px\)\s*\+\s*var\(--mh-subheader-h,\s*0px\)\s*\+\s*8px\);[^}]*scroll-padding-bottom:\s*0px;/
    );

    // Vertical ScrollAreas without data-mh-no-clearance also apply --mh-content-pad to scroll-padding-bottom.
    expect(css).toMatch(
      /:is\(\[data-mh-content\],\s*\[data-mh-back-preview\]\)\s+\[data-slot='scroll-area'\]:not\(\[data-orientation='horizontal'\],\s*\[data-mh-no-clearance\]\)\s+>\s+\.cn-scroll-area-viewport\s*\{[^}]*padding-bottom:\s*var\(--mh-content-pad,\s*0px\);[^}]*scroll-padding-bottom:\s*var\(--mh-content-pad,\s*0px\);/
    );
  });

  it('app.css and PublicPageShell coordinate html scroll-padding-top for sticky LandingNav', () => {
    const shell = readSrc('lib/components/landing/PublicPageShell.svelte');
    expect(shell).toContain('data-mh-public-shell');

    const css = readSrc('app.css');
    expect(css).toMatch(
      /:root:has\(\[data-mh-public-shell\]\)\s*\{\s*scroll-padding-top:\s*calc\(env\(safe-area-inset-top\)\s*\+\s*65px\);/
    );
    expect(css).toMatch(
      /@media\s*\(width\s*>=\s*48rem\)\s*\{\s*:root:has\(\[data-mh-public-shell\]\)\s*\{\s*scroll-padding-top:\s*calc\(env\(safe-area-inset-top\)\s*\+\s*57px\);/
    );
  });

  it('scroll containers with secondary sticky sub-headers define --mh-subheader-h', () => {
    const files = [
      'routes/(app)/directories/+page.svelte',
      'lib/components/v2/HistoryV2.svelte',
      'lib/components/file-browser/TrackList.svelte',
      'lib/components/v2/LibraryArtistsViewV2.svelte',
      'lib/components/v2/inbox/InboxTagReviewV2.svelte',
      'lib/components/v2/SettingsV2.svelte'
    ];
    for (const file of files) {
      expect(readSrc(file), `${file} should set --mh-subheader-h`).toContain('--mh-subheader-h');
    }
  });
});

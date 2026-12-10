import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

describe('landmark, skip-link, and heading structure', () => {
  it('PublicPageShell renders SkipLink, LandingNav, main#main-content, and Footer as siblings inside overflow-x-clip wrapper', () => {
    const shell = readSrc('lib/components/landing/PublicPageShell.svelte');
    expect(shell).toContain('overflow-x-clip');
    expect(shell).not.toContain('overflow-x-hidden');
    expect(shell).toMatch(/<SkipLink\s+targetId="main-content"/);
    expect(shell).toContain('<LandingNav />');
    expect(shell).toMatch(/<main[^>]*id="main-content"[^>]*tabindex="-1"/);
    expect(shell).toContain('<Footer />');

    const navPos = shell.indexOf('<LandingNav />');
    const mainStart = shell.indexOf('<main');
    const mainEnd = shell.indexOf('</main>');
    const footerPos = shell.indexOf('<Footer />');
    expect(navPos).toBeLessThan(mainStart);
    expect(mainEnd).toBeLessThan(footerPos);
  });

  it('landing and prose pages adopt PublicPageShell instead of nesting nav/footer inside main', () => {
    for (const file of ['routes/+page.svelte', 'lib/components/landing/ProsePageView.svelte']) {
      const source = readSrc(file);
      expect(source).toContain('<PublicPageShell>');
      expect(source).not.toContain('<main');
      expect(source).not.toContain('<LandingNav');
      expect(source).not.toContain('<Footer');
    }
  });

  it('AppShellV2 uses SkipLink and renders #mh-content as main outside AppTopBarV2', () => {
    const sidebarInset = readSrc('lib/components/ui/sidebar/sidebar-inset.svelte');
    expect(sidebarInset).toContain('data-slot="sidebar-inset"');
    expect(sidebarInset).not.toContain('<main');

    const appShell = readSrc('lib/components/v2/AppShellV2.svelte');
    expect(appShell).toMatch(/<SkipLink\s+targetId="mh-content"/);
    expect(appShell).toMatch(/<main[\s\S]*id="mh-content"[\s\S]*tabindex="-1"/);
    expect(appShell.indexOf('<AppTopBarV2 />')).toBeLessThan(appShell.indexOf('<main'));
  });

  it('AppSidebarV2 wraps desktop navigation groups in nav[aria-label="Primary"]', () => {
    const sidebar = readSrc('lib/components/v2/AppSidebarV2.svelte');
    expect(sidebar).toMatch(/<nav\s+aria-label="Primary"/);
  });

  it('share player uses h1 for active track title and h2 for album tracklist', () => {
    const share = readSrc('routes/share/[token]/+page.svelte');
    expect(share).toMatch(/<h1[^>]*title=\{activeTrack\.title\}/);
    expect(share).toMatch(/<h2[^>]*>\s*\{payload\?\.album\.title \?\? 'Tracklist'\}/);
  });

  it('artist views render hero title as h2[data-mh-hero-title] so PageToolbarV2 owns the single h1', () => {
    for (const file of [
      'lib/components/catalog/CatalogArtistPage.svelte',
      'lib/components/v2/LibraryArtistDetailV2.svelte'
    ]) {
      const source = readSrc(file);
      expect(source).not.toContain('<h1');
      expect(source).toMatch(/<h2[\s\S]*?data-mh-hero-title=""/);
    }
  });
});

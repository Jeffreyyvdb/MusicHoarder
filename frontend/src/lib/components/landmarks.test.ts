import { readdirSync, readFileSync } from 'node:fs';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

function collectSvelteFiles(dir: string): string[] {
  const results: string[] = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const fullPath = join(dir, entry.name);
    if (entry.isDirectory()) {
      results.push(...collectSvelteFiles(fullPath));
    } else if (entry.isFile() && entry.name.endsWith('.svelte')) {
      results.push(fullPath);
    }
  }
  return results;
}

/** Extracts each `<aside ...>` opening tag, respecting quoted strings and Svelte `{...}` expressions. */
function extractAsideOpeningTags(source: string): string[] {
  const tags: string[] = [];
  const pattern = /<aside(?=[\s>/])/g;
  let match: RegExpExecArray | null;
  while ((match = pattern.exec(source)) !== null) {
    let i = match.index + '<aside'.length;
    let braceDepth = 0;
    let quote: '"' | "'" | null = null;
    while (i < source.length) {
      const ch = source[i];
      if (quote) {
        if (ch === '\\') {
          i += 2;
          continue;
        }
        if (ch === quote) quote = null;
      } else if (ch === '"' || ch === "'") {
        quote = ch;
      } else if (ch === '{') {
        braceDepth++;
      } else if (ch === '}') {
        braceDepth = Math.max(0, braceDepth - 1);
      } else if (ch === '>' && braceDepth === 0) {
        tags.push(source.slice(match.index, i + 1));
        break;
      }
      i++;
    }
  }
  return tags;
}

function hasNonEmptyAriaLabel(openingTag: string): boolean {
  const staticAttr = /\baria-label(?:ledby)?\s*=\s*(?:"([^"]*)"|'([^']*)')/g;
  for (const m of openingTag.matchAll(staticAttr)) {
    const val = (m[1] ?? m[2] ?? '').trim();
    if (val.length > 0) return true;
  }
  const dynamicAttr = /\baria-label(?:ledby)?\s*=\s*\{([^}]+)\}/g;
  for (const m of openingTag.matchAll(dynamicAttr)) {
    const expr = (m[1] ?? '').trim();
    if (expr.length > 0 && expr !== "''" && expr !== '""') return true;
  }
  return false;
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

  it('every <aside> landmark in frontend/src has a non-empty aria-label or aria-labelledby', () => {
    const svelteFiles = collectSvelteFiles(SRC);
    const asideHits: string[] = [];
    const unlabeled: string[] = [];

    for (const filePath of svelteFiles) {
      const source = readFileSync(filePath, 'utf8');
      const tags = extractAsideOpeningTags(source);
      const relPath = relative(SRC, filePath);
      for (const tag of tags) {
        asideHits.push(relPath);
        if (!hasNonEmptyAriaLabel(tag)) {
          unlabeled.push(`${relPath}: ${tag}`);
        }
      }
    }

    expect(asideHits.length).toBeGreaterThan(0);
    expect(unlabeled).toEqual([]);
  });

  it('ImportPipelineDrawer links <aside> via aria-labelledby to its <h2> Import pipeline title', () => {
    const drawer = readSrc('lib/components/pipeline/ImportPipelineDrawer.svelte');
    const asideTags = extractAsideOpeningTags(drawer);
    expect(asideTags).toHaveLength(1);

    const labelledByMatch = asideTags[0].match(/\baria-labelledby=(?:\{([^}]+)\}|"([^"]+)")/);
    expect(labelledByMatch).not.toBeNull();
    const idToken = (labelledByMatch![1] ?? labelledByMatch![2] ?? '').trim();
    expect(idToken.length).toBeGreaterThan(0);

    const expectedIdAttr = labelledByMatch![1] ? `id={${idToken}}` : `id="${idToken}"`;
    expect(drawer).toContain(
      `<h2 ${expectedIdAttr} class="text-sm font-semibold">Import pipeline</h2>`
    );
  });

  it('QualityList and NowPlayingLayout default their desktop <aside> accessible names', () => {
    const qualityList = readSrc('lib/components/quality/QualityList.svelte');
    expect(qualityList).toContain("listLabel = 'Quality tracks'");
    expect(qualityList).toMatch(/<aside[\s\S]*?aria-label=\{listLabel\}/);

    const nowPlaying = readSrc('lib/components/file-browser/now-playing/NowPlayingLayout.svelte');
    expect(nowPlaying).toContain("playerLabel = 'Now playing'");
    expect(nowPlaying).toMatch(/<aside[\s\S]*?aria-label=\{playerLabel\}/);
  });
});

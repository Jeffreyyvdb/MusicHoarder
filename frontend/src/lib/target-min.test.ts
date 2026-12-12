import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

const SRC_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), '..');

describe('mh-target-min WCAG 2.2 SC 2.5.8 target size utility', () => {
  it('defines @utility mh-target-min in app.css with a 24x24px box model', () => {
    const css = readFileSync(resolve(SRC_ROOT, 'app.css'), 'utf8');
    const match = css.match(/@utility\s+mh-target-min\s*\{([^}]*)\}/);
    expect(match).not.toBeNull();
    const body = match![1];
    expect(body).toContain('display: inline-flex;');
    expect(body).toContain('align-items: center;');
    expect(body).toContain('min-height: 24px;');
    expect(body).toContain('min-width: 24px;');
  });

  it('applies mh-target-min to AI-flagged issue Tooltip.Trigger buttons and keeps gap-y-1.5', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/v2/inbox/InboxAiFlaggedV2.svelte'),
      'utf8'
    );
    expect(src).toMatch(/flex\s+flex-wrap\s+gap-x-4\s+gap-y-1\.5/);
    const triggerMatch = src.match(/<Tooltip\.Trigger[\s\S]*?>/);
    expect(triggerMatch).not.toBeNull();
    expect(triggerMatch![0]).toMatch(/\bmh-target-min\b/);
  });

  it('uses a single shared setupLink snippet with mh-target-min outside <label> in ProviderModulesPanel', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/settings/ProviderModulesPanel.svelte'),
      'utf8'
    );

    // Exactly one setup link anchor definition inside a shared snippet.
    const setupAnchors = [...src.matchAll(/<a\b[^>]*href=\{setup\.href\}[^>]*>/g)];
    expect(setupAnchors).toHaveLength(1);
    expect(setupAnchors[0][0]).toMatch(/\bmh-target-min\b/);

    // Rendered in both sortable and fixed provider branches.
    const renders = [...src.matchAll(/\{@render\s+setupLink\(setup\)\}/g)];
    expect(renders).toHaveLength(2);

    // Setup links remain outside <label> elements.
    const labels = [...src.matchAll(/<label\b[\s\S]*?<\/label>/g)];
    expect(labels.length).toBeGreaterThan(0);
    for (const label of labels) {
      expect(label[0]).not.toMatch(/<a\b/);
      expect(label[0]).not.toContain('setupLink');
    }
  });

  it('applies mh-target-min to Footer navigation links while retaining 44px coarse-pointer targets', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'lib/components/landing/Footer.svelte'), 'utf8');
    const anchorMatch = src.match(/<a\b[^>]*href=\{link\.href\}[\s\S]*?>/);
    expect(anchorMatch).not.toBeNull();
    expect(anchorMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(anchorMatch![0]).toContain('pointer-coarse:min-h-11');
    expect(anchorMatch![0]).toContain('pointer-coarse:min-w-11');
  });

  it('applies mh-target-min to TrackList artist and album links and wraps truncated text in an inner span', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/file-browser/TrackList.svelte'),
      'utf8'
    );

    const artistMatch = src.match(/<a\b[^>]*href=\{artistHref\(song\)\}[\s\S]*?<\/a>/);
    expect(artistMatch).not.toBeNull();
    expect(artistMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(artistMatch![0]).toMatch(/\bmax-w-full\b/);
    expect(artistMatch![0]).toMatch(
      /<span\b[^>]*class="[^"]*\btruncate\b[^"]*"[^>]*>[\s\S]*?artistOf\(song\)/
    );

    const albumMatch = src.match(/<a\b[^>]*href=\{albumHref\(song\)\}[\s\S]*?<\/a>/);
    expect(albumMatch).not.toBeNull();
    expect(albumMatch![0]).toMatch(/@xl:mh-target-min\b/);
    expect(albumMatch![0]).toMatch(/\bmax-w-full\b/);
    expect(albumMatch![0]).not.toMatch(/@xl:block\b/);
    expect(albumMatch![0]).toMatch(
      /<span\b[^>]*class="[^"]*\btruncate\b[^"]*"[^>]*>[\s\S]*?song\.album/
    );
  });
});

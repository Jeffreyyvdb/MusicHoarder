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

  it('applies md:mh-target-min to LandingNav desktop links while preserving mobile hidden and 44px touch targets', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'lib/components/landing/LandingNav.svelte'), 'utf8');
    const linkMatch = src.match(/const\s+link\s*=\s*'([^']+)'/);
    expect(linkMatch).not.toBeNull();
    const cls = linkMatch![1];
    expect(cls).toMatch(/\bhidden\b/);
    expect(cls).toMatch(/\bmd:mh-target-min\b/);
    expect(cls).not.toMatch(/(?:^|\s)mh-target-min(?:\s|$)/);
    expect(cls).toContain('pointer-coarse:min-h-11');
    expect(cls).toContain('pointer-coarse:min-w-11');
  });

  it('applies mh-target-min to the grader-trial unsupported checkbox label while keeping the checkbox size-4', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'routes/(app)/grader-trial/+page.svelte'), 'utf8');
    const labelMatch = src.match(/<label\b[^>]*>[\s\S]*?unsupported-\$\{k\}[\s\S]*?<\/label>/);
    expect(labelMatch).not.toBeNull();
    expect(labelMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(labelMatch![0]).toMatch(/<input\b[^>]*class="[^"]*\bsize-4\b[^"]*"/);
  });

  it('applies mh-target-min to the InboxTagReviewV2 status Tooltip.Trigger button', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/v2/inbox/InboxTagReviewV2.svelte'),
      'utf8'
    );
    const triggerMatch = src.match(/<Tooltip\.Trigger[\s\S]*?>/);
    expect(triggerMatch).not.toBeNull();
    expect(triggerMatch![0]).toMatch(/\bmh-target-min\b/);
  });

  it('applies mh-target-min to the quality removable issue filter pill while preserving coarse-pointer touch expansion', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'routes/(app)/quality/+page.svelte'), 'utf8');
    const pillMatch = src.match(/\{#snippet\s+issuePill\(\)\}[\s\S]*?\{\/snippet\}/);
    expect(pillMatch).not.toBeNull();
    expect(pillMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(pillMatch![0]).toContain('pointer-coarse:after:-inset-x-2');
    expect(pillMatch![0]).toContain('pointer-coarse:after:-inset-y-2.5');
  });

  it('applies mh-target-min to the directories hero filter legend button while preserving coarse-pointer touch expansion', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'routes/(app)/directories/+page.svelte'), 'utf8');
    const btnMatch = src.match(/<button\b[^>]*onclick=\{\(\) => \(filter = target\)\}[\s\S]*?>/);
    expect(btnMatch).not.toBeNull();
    expect(btnMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(btnMatch![0]).toContain('pointer-coarse:after:-inset-x-1.5');
    expect(btnMatch![0]).toContain('pointer-coarse:after:-inset-y-[13px]');
  });

  it('expands the VolumeControl slider to >=24px (h-6) and gates after: hit expansion on feel === slide for hardware skin compatibility', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/file-browser/now-playing/VolumeControl.svelte'),
      'utf8'
    );
    const muteMatch = src.match(/<button\b[^>]*data-mh-vol-mute[\s\S]*?>/);
    expect(muteMatch).not.toBeNull();
    expect(muteMatch![0]).toMatch(/\bsize-8\b/);

    const sliderMatch = src.match(/<div\b[^>]*role="slider"[\s\S]*?onpointerdown=/);
    expect(sliderMatch).not.toBeNull();
    expect(sliderMatch![0]).toMatch(/\bh-6\b/);
    expect(sliderMatch![0]).not.toMatch(/\bh-4\b/);
    expect(sliderMatch![0]).toMatch(/feel === 'slide' &&[^,\n]*after:-inset-y-1/);
  });

  it('applies mh-target-min and focus-ring to the ArtistDiscographyV2 desktop Show all button', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/v2/ArtistDiscographyV2.svelte'),
      'utf8'
    );
    const btnMatch = src.match(/<button\b[^>]*aria-controls="artist-discography-list"[\s\S]*?>/);
    expect(btnMatch).not.toBeNull();
    expect(btnMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(btnMatch![0]).toMatch(/\bfocus-ring\b/);
  });

  it('applies mh-target-min and focus-ring to the CatalogArtistPage desktop Show all button', () => {
    const src = readFileSync(
      resolve(SRC_ROOT, 'lib/components/catalog/CatalogArtistPage.svelte'),
      'utf8'
    );
    const btnMatch = src.match(
      /<button\b[^>]*class="[^"]*\bself-start\b[^"]*"[^>]*onclick=\{\(\) => void expand\(section\.title\)\}[\s\S]*?>/
    );
    expect(btnMatch).not.toBeNull();
    expect(btnMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(btnMatch![0]).toMatch(/\bfocus-ring\b/);
  });

  it('applies mh-target-min to the offline banner Open Downloads button while preserving min-h-9, focus-ring, and underline', () => {
    const src = readFileSync(resolve(SRC_ROOT, 'routes/(app)/+layout.svelte'), 'utf8');
    const bannerMatch = src.match(/<div\b[^>]*data-mh-banner=""[\s\S]*?>/);
    expect(bannerMatch).not.toBeNull();
    expect(bannerMatch![0]).toMatch(/\bmin-h-9\b/);

    const btnMatch = src.match(/<button\b[\s\S]*?handleOpenOfflineDownloads\(\)[\s\S]*?>/);
    expect(btnMatch).not.toBeNull();
    expect(btnMatch![0]).toMatch(/\bmh-target-min\b/);
    expect(btnMatch![0]).toMatch(/\bfocus-ring\b/);
    expect(btnMatch![0]).toMatch(/\bunderline\b/);
  });
});

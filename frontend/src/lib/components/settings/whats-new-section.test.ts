import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

const mockedReleases = vi.hoisted(() => [
  {
    version: '2.12.0',
    notes: [
      {
        kind: 'feature' as const,
        area: 'playlists',
        text: 'Import M3U playlists from the browser',
        pr: 1403,
        date: '2026-12-22'
      },
      {
        kind: 'fix' as const,
        area: null,
        text: 'Keep playing after skipping a track',
        pr: null,
        date: '2026-12-22'
      }
    ]
  }
]);

vi.mock('../../../../release-notes/data.mjs', () => ({
  default: mockedReleases
}));

const { default: WhatsNewSection } = await import('./WhatsNewSection.svelte');

describe('WhatsNewSection', () => {
  it('renders ExternalLink only on rows with href and keeps rel="noopener noreferrer"', () => {
    const { body } = render(WhatsNewSection);

    // Extract every grouped-list-row element.
    const rowMatches = [
      ...body.matchAll(/<(a|button|div)\b[^>]*data-slot="grouped-list-row"[^>]*>[\s\S]*?<\/\1>/g)
    ];
    expect(rowMatches.length).toBeGreaterThanOrEqual(4);

    const prRow = rowMatches.find((m) =>
      m[0].includes('Import M3U playlists from the browser')
    )?.[0];
    const plainRow = rowMatches.find((m) =>
      m[0].includes('Keep playing after skipping a track')
    )?.[0];
    const footerRow = rowMatches.find((m) => m[0].includes('Older releases on GitHub'))?.[0];

    expect(prRow).toBeDefined();
    expect(prRow).toMatch(/^<a\b/);
    expect(prRow).toContain('href="https://github.com/Jeffreyyvdb/MusicHoarder/pull/1403"');
    expect(prRow).toContain('target="_blank"');
    expect(prRow).toContain('rel="noopener noreferrer"');
    expect(prRow).toContain('lucide-external-link');
    expect(prRow).toContain('aria-hidden="true"');

    expect(plainRow).toBeDefined();
    expect(plainRow).toMatch(/^<div\b/);
    expect(plainRow).not.toContain('href=');
    expect(plainRow).not.toContain('target=');
    expect(plainRow).not.toContain('rel=');
    expect(plainRow).not.toContain('lucide-external-link');

    expect(footerRow).toBeDefined();
    expect(footerRow).toMatch(/^<a\b/);
    expect(footerRow).toContain('href="https://github.com/Jeffreyyvdb/MusicHoarder/releases"');
    expect(footerRow).toContain('target="_blank"');
    expect(footerRow).toContain('rel="noopener noreferrer"');
    expect(footerRow).toContain('lucide-external-link');
    expect(footerRow).toContain('aria-hidden="true"');
    expect(footerRow).not.toContain('lucide-chevron-right');
  });
});

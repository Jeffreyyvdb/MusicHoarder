import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const DISCOVER_V2_PATH = join(import.meta.dirname, 'DiscoverV2.svelte');

describe('DiscoverV2 empty states', () => {
  const source = readFileSync(DISCOVER_V2_PATH, 'utf8');

  it('uses EmptyState with role={null}, Clear search, and Add from link on zero-result searches', () => {
    expect(source).toContain(
      "import { EmptyState } from '#lib/components/ui/empty-state/index.ts';"
    );
    expect(source).toContain('function clearSearch()');
    expect(source).toContain("searchQuery = '';");
    expect(source).toContain("debouncedSearch = '';");
    expect(source).toContain('role={null}');
    expect(source).toContain('title="No playlists match your search"');
    expect(source).toContain("action={{ label: 'Clear search', onclick: clearSearch }}");
    expect(source).toContain("{ label: 'Add from link', icon: Link2, onclick: openAddLinkDialog }");
  });

  it('uses EmptyState with Retry and Back to Discover on empty playlist tracks', () => {
    expect(source).toContain('title="No tracks found"');
    expect(source).toContain('onclick: () => void loadDetail(p.id)');
    expect(source).toContain("{ label: 'Back to Discover', icon: Compass, href: '/discover' }");
  });
});

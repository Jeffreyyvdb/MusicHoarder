import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';

const SRC = join(import.meta.dirname, '..', '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(join(SRC, relativePath), 'utf8');
}

function staticImports(source: string): string[] {
  return source.match(/^\s*import\b[\s\S]*?from\s+['"][^'"]+['"];/gm) ?? [];
}

function staticImportLines(source: string): string {
  return staticImports(source).join('\n');
}

function staticValueImportLines(source: string): string {
  return staticImports(source)
    .filter((stmt) => !/^\s*import\s+type\b/.test(stmt))
    .join('\n');
}

describe('Now Playing lazy loading boundaries', () => {
  it('keeps CatalogTrackPanel and action sheets out of SongDetailHost static imports', () => {
    const host = readSrc('lib/components/v2/SongDetailHost.svelte');
    const imports = staticImportLines(host);

    const forbiddenStaticImports = [
      'CatalogTrackPanel.svelte',
      'AddToPlaylistSheet.svelte',
      'ReportDownloadSheet.svelte'
    ];

    for (const token of forbiddenStaticImports) {
      expect(imports).not.toContain(token);
      expect(host).toContain(`import('#lib/components/`);
      expect(host).toContain(token);
    }

    expect(imports).not.toContain('ShareWithFriendDialog.svelte');
    expect(imports).toContain('LazyOverlay.svelte');
    expect(imports).toContain('TrackPanel.svelte');
    expect(imports).toContain('VideoBackdrop.svelte');
    expect(host).toContain('onError={() => (playlistAddOpen = false)}');
    expect(host).toContain('onError={() => (reportOpen = false)}');

    const shareSheet = readSrc('lib/components/shares/ShareSheet.svelte');
    expect(staticImportLines(shareSheet)).not.toContain('ShareWithFriendDialog.svelte');
    expect(shareSheet).toContain(
      "import('#lib/components/file-browser/ShareWithFriendDialog.svelte')"
    );
    expect(shareSheet).toContain('onError={() => (friendsOpen = false)}');
  });

  it('keeps secondary tabs and sheets out of TrackPanel static value imports', () => {
    const panel = readSrc('lib/components/file-browser/TrackPanel.svelte');
    const valueImports = staticValueImportLines(panel);
    const allImports = staticImportLines(panel);

    const forbiddenStaticValueImports = [
      'VideoWatchTab.svelte',
      'NowPlayingInfo.svelte',
      'NowPlayingLyrics.svelte',
      'VideoLyricsOverlay.svelte',
      'NowPlayingQueue.svelte',
      'ManageVideoSheet.svelte',
      'LyricsCompareSheet.svelte'
    ];

    for (const token of forbiddenStaticValueImports) {
      expect(valueImports).not.toContain(token);
      expect(panel).toContain(token);
    }

    // Type-only import for VideoHousing mirrors share/[token]/+page.svelte.
    expect(allImports).toContain(
      "import type { VideoHousing } from '#lib/components/file-browser/VideoWatchTab.svelte';"
    );
    expect(allImports).toContain('LazyOverlay.svelte');
    expect(allImports).toContain('NowPlayingLayout.svelte');
    expect(allImports).toContain('SongTransport.svelte');
    expect(allImports).toContain('ai-lyrics.svelte.ts');

    // VideoWatchTab must unmount when leaving video mode; Info and sheets stay mounted once opened.
    expect(panel).toMatch(/VideoWatchTab\.svelte['"]\)\}\s*keepMounted=\{false\}/);
    expect(panel).toMatch(/NowPlayingInfo\.svelte['"]\)\}\s*keepMounted=\{true\}/);
    expect(panel).toMatch(/LyricsCompareSheet\.svelte['"]\)\}\s*keepMounted=\{true\}/);
    expect(panel).toMatch(/ManageVideoSheet\.svelte['"]\)\}\s*keepMounted=\{true\}/);
    expect(panel).toContain('onError={() => (compareOpen = false)}');
    expect(panel).toContain('onError={() => (manageVideoOpen = false)}');
  });
});

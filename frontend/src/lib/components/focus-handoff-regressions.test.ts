import { readdirSync, readFileSync } from 'node:fs';
import { relative, resolve } from 'node:path';
import { parse } from 'svelte/compiler';
import { describe, expect, it } from 'vitest';

const SRC = resolve(import.meta.dirname, '..', '..');

function readSrc(relativePath: string): string {
  return readFileSync(resolve(SRC, relativePath), 'utf8');
}

/**
 * Legacy files with pre-existing `<Button disabled={...}>` containing a spinner (`Loader2`/`Spinner`)
 * without `busy={...}`. New files and migrated flows must not be added here — use `Button`'s `busy`
 * prop so async actions keep keyboard focus while in flight.
 */
const LEGACY_DISABLED_SPINNER_BUTTON_FILES = new Set([
  'lib/components/chat/ChatShareTargetV2.svelte',
  'lib/components/chat/ChatThread.svelte',
  'lib/components/directories/DirectoryTreeRow.svelte',
  'lib/components/file-browser/AlbumPage.svelte',
  'lib/components/file-browser/LyricsPanel.svelte',
  'lib/components/file-browser/now-playing/ManageVideoSheet.svelte',
  'lib/components/file-browser/now-playing/NowPlayingLyrics.svelte',
  'lib/components/pipeline/ImportPipelineDrawer.svelte',
  'lib/components/pipeline/PipelineStageCard.svelte',
  'lib/components/spotify/PlaylistDetailView.svelte',
  'lib/components/v2/ArtistActionsV2.svelte',
  'lib/components/v2/DiscoverV2.svelte',
  'lib/components/v2/EditTrackSheet.svelte',
  'lib/components/v2/FollowingV2.svelte',
  'lib/components/v2/PipelineHomeV2.svelte',
  'lib/components/v2/PlaybackActionBar.svelte',
  'lib/components/v2/PlaylistSyncV2.svelte',
  'lib/components/v2/TrackTimelineV2.svelte',
  'lib/components/v2/WishlistSourcePickerSheet.svelte',
  'lib/components/v2/WishlistV2.svelte',
  'routes/(app)/album-quality/+page.svelte',
  'routes/(app)/grader-trial/+page.svelte',
  'routes/(app)/performance/+page.svelte',
  'routes/(app)/quality/+page.svelte',
  'routes/(app)/spotify/+page.svelte'
]);

function astContainsSpinner(node: unknown): boolean {
  if (Array.isArray(node)) return node.some(astContainsSpinner);
  if (!node || typeof node !== 'object') return false;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Loader2' || record.name === 'Spinner')) {
    return true;
  }
  return Object.entries(record).some(
    ([key, value]) => key !== 'metadata' && key !== 'parent' && astContainsSpinner(value)
  );
}

function findDisabledSpinnerButtons(node: unknown, hits: number[] = []): number[] {
  if (Array.isArray(node)) {
    for (const child of node) findDisabledSpinnerButtons(child, hits);
    return hits;
  }
  if (!node || typeof node !== 'object') return hits;
  const record = node as Record<string, unknown>;
  if (record.type === 'Component' && (record.name === 'Button' || record.name === 'PublicButton')) {
    const attrs = (record.attributes ?? []) as Array<{ type?: string; name?: string }>;
    const hasDisabled = attrs.some((a) => a.type === 'Attribute' && a.name === 'disabled');
    const hasBusy = attrs.some((a) => a.type === 'Attribute' && a.name === 'busy');
    if (hasDisabled && !hasBusy && astContainsSpinner(record.fragment)) {
      hits.push(typeof record.start === 'number' ? record.start : 0);
    }
  }
  for (const [key, value] of Object.entries(record)) {
    if (key === 'metadata' || key === 'parent') continue;
    findDisabledSpinnerButtons(value, hits);
  }
  return hits;
}

describe('focus handoff regressions across audited removal and dismissal flows', () => {
  it('prevents new Button/PublicButton async spinner controls from using native disabled without busy', () => {
    const unexpected: string[] = [];
    for (const entry of readdirSync(SRC, { recursive: true })) {
      const rel = String(entry).replaceAll('\\', '/');
      if (!rel.endsWith('.svelte')) continue;
      const source = readSrc(rel);
      if (!source.includes('Button') || !source.includes('disabled')) continue;
      const ast = parse(source, { modern: true });
      const hits = findDisabledSpinnerButtons(ast.fragment);
      if (hits.length > 0 && !LEGACY_DISABLED_SPINNER_BUTTON_FILES.has(rel)) {
        unexpected.push(`${relative(SRC, resolve(SRC, rel))} (${hits.length})`);
      }
    }
    expect(
      unexpected,
      'Use Button/PublicButton `busy={...}` instead of native `disabled` while an async spinner runs'
    ).toEqual([]);
  });
});

import type { LibraryFolderNode, LibraryFolderTrack } from '#lib/api/folders.ts';
import { cleanDisplayName, formatCount, formatTotalDuration } from '#lib/formatters.ts';
import type { PlaybackSource } from '#lib/player-snapshot.ts';
import { filterBySearch, indexForSearch, searchTerms } from '#lib/search/match.ts';
import { shuffleScopes } from '#lib/shuffle-prefs.ts';

export type FolderSort = 'name' | 'tracks' | 'added';

export const FOLDER_SORT_KEYS: readonly FolderSort[] = ['name', 'tracks', 'added'];

export const FOLDER_SORT_LABELS: Record<FolderSort, string> = {
  name: 'Name',
  tracks: 'Track count',
  added: 'Recently added'
};

export function isFolderSort(value: string | null | undefined): value is FolderSort {
  return value === 'name' || value === 'tracks' || value === 'added';
}

export interface FolderBreadcrumb {
  label: string;
  path: string;
}

const nameCollator = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });

export function normalizeFolderPath(path: string | null | undefined): string {
  if (!path) return '';
  return path
    .replaceAll('\\', '/')
    .split('/')
    .map((segment) => segment.trim())
    .filter((segment) => segment.length > 0 && segment !== '.' && segment !== '..')
    .join('/');
}

export function findFolderNode(
  root: LibraryFolderNode | null,
  rawPath: string
): LibraryFolderNode | null {
  if (!root) return null;
  const target = normalizeFolderPath(rawPath);
  if (!target) return root;

  const segments = target.split('/');
  let current: LibraryFolderNode = root;
  for (const segment of segments) {
    const next = current.children.find(
      (child) => child.name.localeCompare(segment, undefined, { sensitivity: 'accent' }) === 0
    );
    if (!next) return null;
    current = next;
  }
  return current;
}

export function folderBreadcrumbs(rawPath: string): FolderBreadcrumb[] {
  const normalized = normalizeFolderPath(rawPath);
  const crumbs: FolderBreadcrumb[] = [{ label: 'All folders', path: '' }];
  if (!normalized) return crumbs;

  let cumulative = '';
  for (const segment of normalized.split('/')) {
    cumulative = cumulative ? `${cumulative}/${segment}` : segment;
    crumbs.push({
      label: cleanDisplayName(segment) || segment,
      path: cumulative
    });
  }
  return crumbs;
}

export function collectDescendantFolders(node: LibraryFolderNode): LibraryFolderNode[] {
  const out: LibraryFolderNode[] = [];
  const stack = [...node.children];
  while (stack.length > 0) {
    const current = stack.shift()!;
    out.push(current);
    if (current.children.length > 0) {
      stack.push(...current.children);
    }
  }
  return out;
}

function addedMsOf(node: LibraryFolderNode): number {
  if (!node.latestAddedAtUtc) return 0;
  const parsed = Date.parse(node.latestAddedAtUtc);
  return Number.isNaN(parsed) ? 0 : parsed;
}

export function compareFolderNodes(
  a: LibraryFolderNode,
  b: LibraryFolderNode,
  sort: FolderSort
): number {
  const byName = () => nameCollator.compare(a.name, b.name) || nameCollator.compare(a.path, b.path);

  if (sort === 'tracks') {
    if (b.trackCount !== a.trackCount) return b.trackCount - a.trackCount;
    return byName();
  }

  if (sort === 'added') {
    const diff = addedMsOf(b) - addedMsOf(a);
    if (diff !== 0) return diff;
    return byName();
  }

  return byName();
}

export function querySubfolders(
  current: LibraryFolderNode | null,
  query: string,
  sort: FolderSort
): LibraryFolderNode[] {
  if (!current) return [];
  const terms = searchTerms(query);
  const candidates = terms.length === 0 ? current.children : collectDescendantFolders(current);
  const matched =
    terms.length === 0
      ? candidates
      : filterBySearch(
          indexForSearch(candidates, (folder) => [folder.name, folder.path]),
          terms
        );
  return [...matched].sort((a, b) => compareFolderNodes(a, b, sort));
}

export function filterFolderTracks(
  tracks: readonly LibraryFolderTrack[],
  query: string
): LibraryFolderTrack[] {
  const terms = searchTerms(query);
  if (terms.length === 0) return [...tracks];
  return filterBySearch(
    indexForSearch(tracks, (track) => [track.title, track.artist, track.album ?? '']),
    terms
  );
}

export function formatFolderHeaderMeta(node: LibraryFolderNode): string {
  const parts: string[] = [];
  if (node.subfolderCount > 0) {
    parts.push(formatCount(node.subfolderCount, 'subfolder'));
  }
  parts.push(formatCount(node.trackCount, 'track'));
  if (node.totalDurationSeconds > 0) {
    parts.push(formatTotalDuration(node.totalDurationSeconds));
  }
  return parts.join(' · ');
}

export function formatSubfolderRowMeta(node: LibraryFolderNode): string {
  const parts = [formatCount(node.trackCount, 'track')];
  if (node.totalDurationSeconds > 0) {
    parts.push(formatTotalDuration(node.totalDurationSeconds));
  }
  return parts.join(' · ');
}

export function folderHref(path: string): string {
  const normalized = normalizeFolderPath(path);
  return normalized
    ? `/library?filter=folders&folder=${encodeURIComponent(normalized)}`
    : '/library?filter=folders';
}

export function folderPlaybackSource(node: LibraryFolderNode): PlaybackSource {
  return {
    label: node.path ? cleanDisplayName(node.name) || node.name : 'All folders',
    href: folderHref(node.path),
    shuffleScope: shuffleScopes.library
  };
}

export function formatTrackBadge(extension: string | null | undefined): string | null {
  if (!extension) return null;
  const cleaned = extension.replace(/^\./, '').trim().toUpperCase();
  return cleaned.length > 0 ? cleaned : null;
}

import type {
  PlaylistImportMatchReason,
  PlaylistImportMatchedTrack,
  PlaylistImportPreview,
  PlaylistImportResult
} from '#lib/api-client.ts';
import { playlistImportPreviewAnnouncement } from '#lib/announcements.ts';

export const MAX_M3U_FILE_BYTES = 5 * 1024 * 1024;
export const MAX_LIST_FILE_BYTES = 12 * 1024 * 1024;

const M3U_EXTENSIONS = ['.m3u', '.m3u8'];
const LIST_EXTENSIONS = ['.json', '.csv', ...M3U_EXTENSIONS];

function isM3u(name: string): boolean {
  const lower = name.trim().toLowerCase();
  return M3U_EXTENSIONS.some((ext) => lower.endsWith(ext));
}

/**
 * Whether the missing songs of a file are requested unless the person says otherwise. An M3U lists files
 * someone already has, and importing one never downloaded anything.
 */
export function requestsByDefault(file: Pick<File, 'name'>): boolean {
  return !isM3u(file.name);
}

/** `m3uOnly` is the iPhone app, which imports playlist files and nothing else. */
export function validatePlaylistImportFile(
  file: Pick<File, 'name' | 'size'>,
  m3uOnly: boolean
): string | null {
  const lower = file.name.trim().toLowerCase();
  if (!(m3uOnly ? M3U_EXTENSIONS : LIST_EXTENSIONS).some((ext) => lower.endsWith(ext))) {
    return m3uOnly
      ? 'Only .m3u and .m3u8 playlist files are supported.'
      : 'Choose a .json, .csv, .m3u or .m3u8 file.';
  }
  if (file.size === 0) {
    return 'The selected file is empty.';
  }
  const m3u = isM3u(file.name);
  if (file.size > (m3u ? MAX_M3U_FILE_BYTES : MAX_LIST_FILE_BYTES)) {
    return m3u
      ? 'Playlist file is too large (maximum 5 MB).'
      : 'The file is too large (maximum 12 MB).';
  }
  return null;
}

export function formatMatchReason(reason: PlaylistImportMatchReason): string {
  switch (reason) {
    case 'path':
      return 'Path match';
    case 'filename':
      return 'Filename match';
    case 'metadata':
      return 'Tag match';
  }
}

export function toggleImportExclusion(
  excluded: ReadonlySet<number>,
  sourceIndex: number
): Set<number> {
  const next = new Set(excluded);
  if (next.has(sourceIndex)) next.delete(sourceIndex);
  else next.add(sourceIndex);
  return next;
}

export function clearImportExclusions(): Set<number> {
  return new Set();
}

export function excludeAllImportTracks(
  matched: readonly Pick<PlaylistImportMatchedTrack, 'sourceIndex'>[]
): Set<number> {
  return new Set(matched.map((track) => track.sourceIndex));
}

export function countSelectedImportTracks(matchedCount: number, excludedCount: number): number {
  return Math.max(0, matchedCount - excludedCount);
}

export function areAllImportTracksSelected(
  matched: readonly Pick<PlaylistImportMatchedTrack, 'sourceIndex'>[],
  excluded: ReadonlySet<number>
): boolean {
  return matched.length > 0 && matched.every((track) => !excluded.has(track.sourceIndex));
}

export interface PlaylistImportPreviewControllerDeps {
  m3uOnly: boolean;
  isOpen: () => boolean;
  setParsing: (value: boolean) => void;
  setError: (value: string | null) => void;
  setFile: (value: File | null) => void;
  setRequest: (value: boolean) => void;
  setPreview: (value: PlaylistImportPreview | null) => void;
  setPlaylistName: (value: string) => void;
  setExcluded: (value: Set<number>) => void;
  announce: (message: string) => void;
  previewImport: (file: File, signal: AbortSignal) => Promise<PlaylistImportPreview>;
  captureFocusHandoff: () => { moveAfterTick: (succeeded: boolean) => void };
}

/**
 * Coordinates M3U/list preview requests with an `AbortController` and a monotonic sequence token
 * so closing, reopening, unmounting, or picking another file can never let a stale preview
 * overwrite fresh sheet state or trigger stale announcements/focus handoffs.
 */
export function createPlaylistImportPreviewController(deps: PlaylistImportPreviewControllerDeps) {
  let requestSeq = 0;
  let abortController: AbortController | null = null;

  function cancel(): void {
    requestSeq += 1;
    abortController?.abort();
    abortController = null;
    deps.setParsing(false);
  }

  async function processFile(picked: File): Promise<void> {
    const validationError = validatePlaylistImportFile(picked, deps.m3uOnly);
    if (validationError) {
      deps.setError(validationError);
      return;
    }

    const seq = ++requestSeq;
    abortController?.abort();
    const controller = new AbortController();
    abortController = controller;

    const isStale = () => seq !== requestSeq || controller.signal.aborted || !deps.isOpen();

    const handoff = deps.captureFocusHandoff();
    deps.setParsing(true);
    deps.setError(null);
    let succeeded = false;
    deps.announce('Reading the file…');
    try {
      const read = await deps.previewImport(picked, controller.signal);
      if (isStale()) return;
      deps.setFile(picked);
      deps.setRequest(requestsByDefault(picked));
      deps.setPreview(read);
      deps.setPlaylistName(read.suggestedName ?? '');
      deps.setExcluded(clearImportExclusions());
      deps.announce(
        playlistImportPreviewAnnouncement(
          read.matchedCount,
          read.matchedCount + read.unmatchedCount + read.alreadyRequestedCount
        )
      );
      succeeded = true;
    } catch (err) {
      if (isStale()) return;
      deps.setError(err instanceof Error ? err.message : 'Could not read the file.');
    } finally {
      if (abortController === controller) {
        abortController = null;
      }
      if (seq === requestSeq) {
        deps.setParsing(false);
      }
    }
    if (isStale()) return;
    handoff.moveAfterTick(succeeded);
  }

  return { cancel, processFile };
}

export function formatImportActionLabel(selectedCount: number): string {
  if (selectedCount <= 0) return 'Import';
  return `Import ${selectedCount} ${selectedCount === 1 ? 'Track' : 'Tracks'}`;
}

function songs(count: number): string {
  return `${count.toLocaleString()} ${count === 1 ? 'song' : 'songs'}`;
}

export function leftOutMessage(count: number): string {
  return `Your limit leaves ${songs(count)} out. Import the same file again later to add the rest.`;
}

/** What confirming this preview does, given the rows left out and whether to ask for the rest. */
export function importPlan(
  preview: PlaylistImportPreview,
  excludedCount: number,
  request: boolean
): {
  canImport: boolean;
  actionLabel: string;
  makesPlaylist: boolean;
  /** Why asking for the missing songs leaves nothing to import, unless the limit is the reason. */
  nothingToRequest: string | null;
} {
  const onePlaylist = preview.suggestedName !== null;
  const inLibrary = preview.matchedCount - excludedCount;
  const hasNamedMatch = preview.playlists.some((p) => p.matchedCount > 0);
  const makesPlaylist = onePlaylist || preview.playlists.length > 0;

  if (!request) {
    return {
      canImport: inLibrary > 0 && (onePlaylist || hasNamedMatch),
      actionLabel: onePlaylist ? formatImportActionLabel(inLibrary) : 'Import',
      makesPlaylist,
      nothingToRequest: null
    };
  }

  const addsSomething =
    preview.requestCount > 0 ||
    (makesPlaylist && (inLibrary > 0 || preview.alreadyRequestedCount > 0));
  return {
    canImport: addsSomething,
    // The count is on the switch's row: a longer label runs into the title on a phone.
    actionLabel: 'Import',
    makesPlaylist,
    nothingToRequest:
      addsSomething || preview.leftOutCount > 0 ? null : nothingToRequest(preview, excludedCount)
  };
}

function nothingToRequest(preview: PlaylistImportPreview, excludedCount: number): string {
  if (preview.unmatchedCount > 0)
    return 'The missing songs have no artist and title in this file, so they cannot be requested.';
  if (preview.matchedCount > 0 && excludedCount === preview.matchedCount)
    return 'Select at least one song.';
  return 'Every song in this file is already in your library or requested.';
}

function playlists(count: number): string {
  return `${count.toLocaleString()} ${count === 1 ? 'playlist' : 'playlists'}`;
}

/** What an import did, one sentence a line. */
export function importResultLines(result: PlaylistImportResult): string[] {
  const lines: string[] = [];
  if (result.requested > 0) lines.push(`${songs(result.requested)} requested.`);
  if (result.inLibrary > 0) lines.push(`${songs(result.inLibrary)} already in your library.`);
  if (result.alreadyRequested > 0)
    lines.push(`${songs(result.alreadyRequested)} already requested.`);
  const updated = result.playlistIds.length - result.createdPlaylists;
  if (result.createdPlaylists > 0) lines.push(`${playlists(result.createdPlaylists)} created.`);
  if (updated > 0) lines.push(`${playlists(updated)} updated.`);
  if (result.leftOut > 0)
    lines.push(
      `Your limit left ${songs(result.leftOut)} out. Import the same file again later to add the rest.`
    );
  if (lines.length === 0) lines.push('Nothing new to add.');
  return lines;
}

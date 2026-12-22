import {
  FAVOURITES_COLLECTION_ID,
  PICKED_COLLECTION_ID,
  type DownloadLibraryCollection,
  type DownloadState
} from '#lib/native/downloads.ts';

export interface RemoveDownloadDescriptionInput {
  songId: number;
  songTitle: string;
  state: DownloadState | null;
  collections: readonly DownloadLibraryCollection[];
}

/**
 * Returns formatted display labels for every named downloaded collection (albums, playlists,
 * Favourites) that contains `songId`. Excludes the synthetic `PICKED_COLLECTION_ID` bucket so copy
 * never refers to individual downloads as a playlist named "Songs".
 */
export function affectedDownloadCollections(
  songId: number,
  collections: readonly DownloadLibraryCollection[]
): string[] {
  const labels: string[] = [];
  for (const collection of collections) {
    if (collection.id === PICKED_COLLECTION_ID) continue;
    if (!collection.songIds.includes(songId)) continue;
    if (collection.id === FAVOURITES_COLLECTION_ID) {
      labels.push(collection.title.trim() || 'Favourites');
    } else {
      const name = collection.title.trim() || collection.id;
      labels.push(`“${name}”`);
    }
  }
  return labels;
}

/** Formats 1, 2, or 3+ affected collection labels with an overflow count past two. */
export function formatAffectedCollections(labels: readonly string[]): string {
  if (labels.length === 0) return '';
  if (labels.length === 1) return labels[0];
  if (labels.length === 2) return `${labels[0]} and ${labels[1]}`;
  const overflow = labels.length - 2;
  return `${labels[0]}, ${labels[1]}, and ${overflow.toLocaleString()} ${overflow === 1 ? 'other download' : 'other downloads'}`;
}

/**
 * Builds plain-language scope copy for the track-level Remove download confirmation dialog.
 */
export function removeDownloadDescription(input: RemoveDownloadDescriptionInput): string {
  const { songId, songTitle, state, collections } = input;
  const affected = affectedDownloadCollections(songId, collections);
  const scope = formatAffectedCollections(affected);

  if (state === 'waiting') {
    const target = scope ? `from ${scope}` : 'from this iPhone';
    return `Removes the pending download of “${songTitle}” ${target}. It stays in your library and requires Wi-Fi to download again.`;
  }

  if (state === 'failed') {
    const target = scope ? `from ${scope}` : 'from this iPhone';
    return `Removes the failed download of “${songTitle}” ${target}. It stays in your library and requires Wi-Fi to download again.`;
  }

  if (scope) {
    return `Removes “${songTitle}” from ${scope} on this iPhone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.`;
  }

  return `Removes “${songTitle}” from this iPhone. It stays in your library, needs a connection to play, and requires Wi-Fi to download again.`;
}

/**
 * Labels and swatches for the storage breakdown, keyed by the API's string keys. Shared by the
 * sidebar's segmented bar and the breakdown dialog, so a category is the same colour in both.
 * Unknown keys fall back to the "other" entry: a bucket the server adds later renders instead of
 * breaking an older client.
 */
import type {
  ApiOverview,
  StorageCategoryKey,
  StorageOriginKey,
  StorageUsageSnapshot,
  StorageVolume
} from '#lib/api-client.ts';
import { formatBytesShort } from '#lib/formatters.ts';

export type StorageCategoryMeta = { label: string; description: string; color: string };
export type StorageOriginMeta = { label: string; color: string };

const CATEGORY_META: Record<StorageCategoryKey, StorageCategoryMeta> = {
  library: {
    label: 'Library',
    description: 'Built tracks in the library output folder',
    color: 'bg-chart-1'
  },
  source: {
    label: 'Local files',
    description: 'Your own files in the source folder',
    color: 'bg-chart-2'
  },
  staging: {
    label: 'Download staging',
    description: 'Downloads not yet released after building',
    color: 'bg-chart-4'
  },
  synced: {
    label: 'Synced',
    description: 'Received from another MusicHoarder instance',
    color: 'bg-chart-3'
  },
  soulseekStaging: {
    label: 'Soulseek staging',
    description: 'Completed downloads from Soulseek',
    color: 'bg-orange-500'
  },
  videos: { label: 'Music videos', description: 'Clips and their thumbnails', color: 'bg-chart-5' },
  covers: {
    label: 'Album covers',
    description: 'Cover images in the library folders',
    color: 'bg-sky-500'
  },
  thumbnailCache: {
    label: 'Thumbnail cache',
    description: 'Resized covers; safe to delete, regenerates',
    color: 'bg-teal-500'
  },
  playlists: {
    label: 'Playlists',
    description: 'Exported playlist files',
    color: 'bg-violet-500'
  },
  untracked: {
    label: 'Untracked audio',
    description: 'Audio files no library track points at',
    color: 'bg-rose-500'
  },
  temp: {
    label: 'Temporary',
    description: 'In-flight uploads and hidden folders',
    color: 'bg-muted-foreground/60'
  },
  other: {
    label: 'Other files',
    description: 'Everything else in the managed folders',
    color: 'bg-muted-foreground/40'
  }
};

const ORIGIN_META: Record<StorageOriginKey, StorageOriginMeta> = {
  spotifyLiked: { label: 'Spotify Liked Songs', color: 'bg-chart-1' },
  spotifyPlaylist: { label: 'Spotify playlists', color: 'bg-chart-2' },
  deezerPlaylist: { label: 'Deezer playlists', color: 'bg-chart-3' },
  youtubePlaylist: { label: 'YouTube playlists', color: 'bg-red-500' },
  directUrl: { label: 'Added from a URL', color: 'bg-chart-4' },
  albumCompletion: { label: 'Album completion', color: 'bg-chart-5' },
  artistRelease: { label: 'Artist releases', color: 'bg-indigo-500' },
  otherDownload: { label: 'Other downloads', color: 'bg-orange-500' },
  synced: { label: 'Synced from another instance', color: 'bg-sky-500' },
  local: { label: 'Local files', color: 'bg-teal-500' }
};

const ROOT_LABELS: Record<string, string> = {
  source: 'the source folder',
  destination: 'the library output folder',
  download: 'the downloads folder',
  videos: 'the videos folder',
  synced: 'the synced folder',
  coverCache: 'the thumbnail cache',
  slskd: 'the Soulseek downloads folder'
};

export function categoryMeta(key: string): StorageCategoryMeta {
  return (CATEGORY_META as Record<string, StorageCategoryMeta>)[key] ?? CATEGORY_META.other;
}

export function originMeta(key: string): StorageOriginMeta {
  return (
    (ORIGIN_META as Record<string, StorageOriginMeta>)[key] ?? {
      label: key,
      color: 'bg-muted-foreground/40'
    }
  );
}

export function rootLabel(key: string): string {
  return ROOT_LABELS[key] ?? key;
}

/** How full one volume is. `nearlyFull` starts at 85%, while there is still time to make room. */
export function volumeUsage(volume: StorageVolume): {
  usedBytes: number;
  pct: number;
  nearlyFull: boolean;
} {
  const usedBytes = volume.totalBytes - volume.freeBytes;
  const pct = volume.totalBytes > 0 ? (usedBytes / volume.totalBytes) * 100 : 0;
  return { usedBytes, pct, nearlyFull: pct >= 85 };
}

/** The volume new music lands on: the library's, or the downloads' when there is no library folder. */
export function libraryVolume(snapshot: StorageUsageSnapshot): StorageVolume | null {
  const volumeOf = (key: string) => {
    const path = snapshot.roots.find((r) => r.key === key)?.volume;
    return snapshot.volumes.find((v) => v.samplePath === path) ?? null;
  };
  return volumeOf('destination') ?? volumeOf('download');
}

/** What a volume holds, in a few words: "Library and downloads". */
export function volumeLabel(snapshot: StorageUsageSnapshot, volume: StorageVolume): string {
  const keys = snapshot.roots.filter((r) => r.volume === volume.samplePath).map((r) => r.key);
  const main = [
    keys.includes('destination') && 'library',
    keys.includes('download') && 'downloads',
    keys.includes('source') && 'local files'
  ].filter((name) => name !== false);
  const label =
    main.length > 0
      ? new Intl.ListFormat('en').format(main)
      : keys.length > 0
        ? rootLabel(keys[0])
        : 'other files';
  return label.charAt(0).toUpperCase() + label.slice(1);
}

export type StorageSegment = { key: string; pct: number; color: string };

/**
 * The storage figure and its bar, as every surface shows them — the sidebar footer, the Manage
 * hub's Storage row and the account panel — so the three can't drift in wording or maths. The label
 * reads "920 GB of 1.0 TB" (the iPhone Storage phrasing) for the one volume the library is on:
 * adding volumes up would show free space the library cannot use. Without a known volume it is what
 * MusicHoarder's files take up, split by type; "Measuring…" while the first snapshot is being
 * computed; null when there is nothing to show at all.
 */
export function storageSummary(
  snapshot: StorageUsageSnapshot | null,
  computing: boolean
): { label: string; segments: StorageSegment[] } | null {
  if (!snapshot) return computing ? { label: 'Measuring…', segments: [] } : null;
  const volume = libraryVolume(snapshot);
  if (volume) {
    const { usedBytes, pct, nearlyFull } = volumeUsage(volume);
    return {
      label: `${formatBytesShort(usedBytes)} of ${formatBytesShort(volume.totalBytes)}`,
      segments: [{ key: 'used', pct, color: nearlyFull ? 'bg-warning' : 'bg-chart-1' }]
    };
  }
  const total = snapshot.managedBytes;
  const segments =
    total <= 0
      ? []
      : snapshot.categories
          .filter((c) => c.bytes > 0)
          .map((c) => ({
            key: c.key,
            pct: (c.bytes / total) * 100,
            color: categoryMeta(c.key).color
          }));
  return { label: formatBytesShort(total), segments };
}

/** The folders the pipeline watches (source, destination), from an overview. */
export function watchedFolders(
  overview: ApiOverview | null | undefined
): { label: 'Source' | 'Destination'; path: string }[] {
  const folders: { label: 'Source' | 'Destination'; path: string }[] = [];
  if (overview?.sourcePath) folders.push({ label: 'Source', path: overview.sourcePath });
  if (overview?.destinationPath)
    folders.push({ label: 'Destination', path: overview.destinationPath });
  return folders;
}

/** "Watching 2 folders" — null when there are none to speak of. */
export function watchingLabel(count: number): string | null {
  return count > 0 ? `Watching ${count} ${count === 1 ? 'folder' : 'folders'}` : null;
}

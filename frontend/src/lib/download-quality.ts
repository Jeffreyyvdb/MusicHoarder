import { isStreamQuality, type StreamQuality } from '#lib/playback-quality.ts';

export const DOWNLOAD_QUALITY_STORAGE_KEY = 'mh:download-quality';

/** The quality picked for downloads on this phone; the original when none was. */
export function readDownloadQuality(): StreamQuality {
  try {
    const raw = localStorage.getItem(DOWNLOAD_QUALITY_STORAGE_KEY);
    const value = raw === null || raw === 'original' ? 'original' : Number(raw);
    return isStreamQuality(value) ? value : 'original';
  } catch {
    return 'original';
  }
}

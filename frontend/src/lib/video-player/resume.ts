/**
 * Where each music video was left, so watching it again picks up there (YouTube's resume). Kept in
 * localStorage, per browser, as one small map: a key per video, its position in song seconds and
 * when it was saved. Only the newest entries are kept, and an old one is forgotten.
 */

export const RESUME_STORAGE_KEY = 'mh:video-resume';

/** Fewer seconds in than this is not worth resuming. */
export const RESUME_MIN_S = 10;

/** Closer to the end than this counts as finished, and forgets the position. */
export const RESUME_END_MARGIN_S = 15;

/** A position older than this is forgotten. */
export const RESUME_MAX_AGE_MS = 30 * 24 * 60 * 60 * 1000;

/** How many videos are remembered. */
export const RESUME_MAX_ENTRIES = 50;

type Entry = { t: number; at: number };
type ResumeMap = Record<string, Entry>;

type Storage = Pick<globalThis.Storage, 'getItem' | 'setItem'>;

function defaultStorage(): Storage | null {
  try {
    return globalThis.localStorage ?? null;
  } catch {
    return null;
  }
}

function read(storage: Storage | null): ResumeMap {
  if (!storage) return {};
  try {
    const parsed: unknown = JSON.parse(storage.getItem(RESUME_STORAGE_KEY) ?? '{}');
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return {};
    const map: ResumeMap = {};
    for (const [key, value] of Object.entries(parsed)) {
      const entry = value as Partial<Entry> | null;
      if (typeof entry?.t === 'number' && typeof entry.at === 'number') {
        map[key] = { t: entry.t, at: entry.at };
      }
    }
    return map;
  } catch {
    return {};
  }
}

function write(storage: Storage | null, map: ResumeMap, now: number) {
  if (!storage) return;
  const newest = Object.entries(map)
    .filter(([, entry]) => now - entry.at <= RESUME_MAX_AGE_MS)
    .toSorted((a, b) => b[1].at - a[1].at)
    .slice(0, RESUME_MAX_ENTRIES);
  try {
    storage.setItem(RESUME_STORAGE_KEY, JSON.stringify(Object.fromEntries(newest)));
  } catch {
    // Full or blocked storage: resuming is a convenience.
  }
}

function resumable(position: number, duration: number): boolean {
  return (
    Number.isFinite(position) &&
    position >= RESUME_MIN_S &&
    (!(duration > 0) || position < duration - RESUME_END_MARGIN_S)
  );
}

/** The position to resume `key` at, or null when there is none worth resuming. */
export function readResume(
  key: string,
  duration: number,
  now = Date.now(),
  storage: Storage | null = defaultStorage()
): number | null {
  const entry = read(storage)[key];
  if (!entry || now - entry.at > RESUME_MAX_AGE_MS) return null;
  return resumable(entry.t, duration) ? entry.t : null;
}

/** Remember `position` for `key`; one too early or too near the end forgets it instead. */
export function saveResume(
  key: string,
  position: number,
  duration: number,
  now = Date.now(),
  storage: Storage | null = defaultStorage()
): void {
  const map = read(storage);
  if (resumable(position, duration)) map[key] = { t: Math.floor(position), at: now };
  else if (key in map) delete map[key];
  else return;
  write(storage, map, now);
}

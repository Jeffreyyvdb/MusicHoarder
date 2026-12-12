import type { ListeningSkip, ListeningSkipSource } from '#lib/api-client.ts';
import { getSongStreamUrl } from '#lib/media-urls.ts';

export type SkipSource = ListeningSkipSource;
export type SkipEntry = ListeningSkip;

export interface SkipPress {
  songId: number;
  positionSeconds: number | null;
  source: SkipSource;
}

export const SKIP_OUTBOX_MAX = 500;
export const SKIP_MAX_AGE_MS = 90 * 24 * 60 * 60 * 1000;
export const SKIP_BATCH = 200;

const SOURCES: readonly SkipSource[] = ['app', 'system', 'widget', 'assistant'];

let account: string | null = null;
let flushing: Promise<void> | null = null;
let flushAgain = false;

type SkipApiClient = Pick<
  typeof import('#lib/api-client.ts'),
  'ApiError' | 'isPermissionError' | 'postListeningSkips'
>;
let cachedSkipApi: SkipApiClient | null = null;
let skipApiPromise: Promise<SkipApiClient> | null = null;

function loadSkipApi(): Promise<SkipApiClient> {
  if (cachedSkipApi) return Promise.resolve(cachedSkipApi);
  skipApiPromise ??= import('#lib/api-client.ts').then((mod) => {
    cachedSkipApi = mod;
    return mod;
  });
  return skipApiPromise;
}

function keyFor(userId: string): string {
  return `mh:skips:${userId}`;
}

function isEntry(value: unknown): value is SkipEntry {
  if (typeof value !== 'object' || value === null) return false;
  const entry = value as Partial<SkipEntry>;
  return (
    typeof entry.id === 'string' &&
    typeof entry.songId === 'number' &&
    typeof entry.skippedAtUtc === 'string' &&
    (entry.positionSeconds === null || typeof entry.positionSeconds === 'number') &&
    SOURCES.includes(entry.source as SkipSource)
  );
}

function read(userId: string): SkipEntry[] | null {
  let raw: string | null;
  try {
    raw = localStorage.getItem(keyFor(userId));
  } catch {
    return null;
  }
  if (!raw) return [];
  try {
    const parsed: unknown = JSON.parse(raw);
    return Array.isArray(parsed) ? parsed.filter(isEntry) : [];
  } catch {
    return [];
  }
}

function write(userId: string, entries: readonly SkipEntry[]): boolean {
  try {
    if (entries.length === 0) localStorage.removeItem(keyFor(userId));
    else localStorage.setItem(keyFor(userId), JSON.stringify(entries));
    return true;
  } catch {
    return false;
  }
}

function prune(entries: readonly SkipEntry[], now: number): SkipEntry[] {
  return entries
    .filter((entry) => now - Date.parse(entry.skippedAtUtc) <= SKIP_MAX_AGE_MS)
    .slice(-SKIP_OUTBOX_MAX);
}

function uuid(): string {
  if (typeof crypto.randomUUID === 'function') return crypto.randomUUID();
  // A page served over plain http (a LAN address) has no `randomUUID`.
  const bytes = crypto.getRandomValues(new Uint8Array(16));
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = Array.from(bytes, (byte) => byte.toString(16).padStart(2, '0')).join('');
  return [
    hex.slice(0, 8),
    hex.slice(8, 12),
    hex.slice(12, 16),
    hex.slice(16, 20),
    hex.slice(20)
  ].join('-');
}

/** False when the batch is worth sending again; a refusal (no permission, a bad batch) is not. */
async function send(batch: readonly SkipEntry[]): Promise<boolean> {
  const api = cachedSkipApi ?? (await loadSkipApi());
  try {
    await api.postListeningSkips(batch);
    return true;
  } catch (err) {
    return api.isPermissionError(err) || (err instanceof api.ApiError && err.status === 400);
  }
}

async function drain(userId: string): Promise<void> {
  if (!cachedSkipApi) await loadSkipApi();
  for (;;) {
    if (account !== userId) return;
    const stored = read(userId);
    if (stored === null) return;
    const live = prune(stored, Date.now());
    if (live.length !== stored.length) write(userId, live);
    const batch = live.slice(0, SKIP_BATCH);
    if (batch.length === 0) return;
    if (!(await send(batch))) return;
    const done = new Set(batch.map((entry) => entry.id));
    const rest = (read(userId) ?? []).filter((entry) => !done.has(entry.id));
    if (!write(userId, rest)) return;
  }
}

export function flushSkips(): Promise<void> {
  const userId = account;
  if (userId === null) return Promise.resolve();
  if (flushing) {
    flushAgain = true;
    return flushing;
  }
  flushing = drain(userId).finally(() => {
    flushing = null;
    if (flushAgain) {
      flushAgain = false;
      void flushSkips();
    }
  });
  return flushing;
}

/** Resolves true once the outbox owns the entries, so whoever held them before may let go. */
export async function adoptSkips(entries: readonly SkipEntry[]): Promise<boolean> {
  const userId = account;
  if (userId === null) return false;
  const stored = read(userId);
  const known = new Set(stored?.map((entry) => entry.id));
  const fresh = entries.filter((entry) => !known.has(entry.id));
  if (fresh.length === 0) return true;
  if (stored !== null && write(userId, prune([...stored, ...fresh], Date.now()))) {
    void flushSkips();
    return true;
  }
  return send(fresh.slice(-SKIP_BATCH));
}

/** The account skips are recorded for, or null when none is. */
export function skipAccount(): string | null {
  return account;
}

export function tracksSkips(song: { id: number; streamUrl: string }): boolean {
  // A share link's track streams from its token's URL, and is in nobody's listening history.
  return account !== null && song.streamUrl === getSongStreamUrl(song.id);
}

export function recordSkip(press: SkipPress): void {
  if (account === null) return;
  const position = press.positionSeconds;
  const heard = position !== null && Number.isFinite(position) && position >= 0;
  void adoptSkips([
    {
      id: uuid(),
      songId: press.songId,
      skippedAtUtc: new Date().toISOString(),
      positionSeconds: heard ? position : null,
      source: press.source
    }
  ]);
}

export function startSkipOutbox(userId: string): () => void {
  account = userId;
  void loadSkipApi();
  void flushSkips();
  const onVisibility = () => {
    if (document.visibilityState === 'hidden') void flushSkips();
  };
  document.addEventListener('visibilitychange', onVisibility);
  return () => {
    document.removeEventListener('visibilitychange', onVisibility);
    if (account === userId) account = null;
  };
}

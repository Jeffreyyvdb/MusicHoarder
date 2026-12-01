/**
 * The skips this device has seen and the server has not confirmed yet.
 *
 * A skip is a Next somebody pressed (see `skipToRecord` in `player.svelte.ts` for what counts). It
 * is written here first and sent after, because the press is often the last thing that happens
 * before the tab closes or the phone is locked: what could not be sent waits in `localStorage`, per
 * account, and goes out the next time that account is here. Every entry carries an id made on the
 * device, and the server keeps one row per id, so sending an entry twice is harmless.
 *
 * Nothing is recorded until `startSkipOutbox` has named the account, which the anonymous share
 * page and the demo account never do.
 */

import {
  ApiError,
  getSongStreamUrl,
  isPermissionError,
  postListeningSkips,
  type ListeningSkip,
  type ListeningSkipSource
} from '#lib/api-client.ts';

export type SkipSource = ListeningSkipSource;
export type SkipEntry = ListeningSkip;

/** A skip before it has an id and a time: what the player knows at the press. */
export interface SkipPress {
  songId: number;
  positionSeconds: number | null;
  source: SkipSource;
}

export const SKIP_OUTBOX_MAX = 500;
export const SKIP_MAX_AGE_MS = 90 * 24 * 60 * 60 * 1000;
/** The server's limit on one request. */
export const SKIP_BATCH = 200;

const SOURCES: readonly SkipSource[] = ['app', 'system', 'widget', 'assistant'];

let account: string | null = null;
let flushing: Promise<void> | null = null;
let flushAgain = false;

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

/** The stored entries, or null when this browser gives the page no storage. */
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
    return []; // unreadable, so the next write replaces it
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

/** What is still worth sending: the server drops anything older, and the newest are kept. */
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

/**
 * `sent` and `refused` both mean the entries are done with: a refusal (this account may not record
 * skips, or the server will not take this batch) cannot be retried into a success.
 */
async function send(batch: readonly SkipEntry[]): Promise<'sent' | 'refused' | 'retry'> {
  try {
    await postListeningSkips(batch);
    return 'sent';
  } catch (err) {
    const refused = isPermissionError(err) || (err instanceof ApiError && err.status === 400);
    return refused ? 'refused' : 'retry';
  }
}

async function drain(userId: string): Promise<void> {
  for (;;) {
    const stored = read(userId);
    if (stored === null) return;
    const live = prune(stored, Date.now());
    if (live.length !== stored.length) write(userId, live);
    const batch = live.slice(0, SKIP_BATCH);
    if (batch.length === 0) return;
    if ((await send(batch)) === 'retry') return;
    // Read again: a skip pressed while the request was out is in there now.
    const done = new Set(batch.map((entry) => entry.id));
    const rest = (read(userId) ?? []).filter((entry) => !done.has(entry.id));
    if (!write(userId, rest)) return;
  }
}

/** Send what is waiting. Resolves when this account's outbox has been tried once through. */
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

/**
 * Take entries into the outbox and send them. Resolves true once they are this module's to
 * deliver (stored, or sent when there is no storage), which is when whoever held them before, the
 * app shell's own outbox, may let go of them.
 */
export async function appendSkips(entries: readonly SkipEntry[]): Promise<boolean> {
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
  return (await send(fresh.slice(-SKIP_BATCH))) !== 'retry';
}

/** Whether a Next on `song` is recorded: an account is signed in and the song is in its library. */
export function tracksSkips(song: { id: number; streamUrl: string }): boolean {
  // A share link's track streams from its token's URL, and is in nobody's listening history.
  return account !== null && song.streamUrl === getSongStreamUrl(song.id);
}

export function recordSkip(press: SkipPress): void {
  if (account === null) return;
  const position = press.positionSeconds;
  const heard = position !== null && Number.isFinite(position) && position >= 0;
  void appendSkips([
    {
      id: uuid(),
      songId: press.songId,
      skippedAtUtc: new Date().toISOString(),
      positionSeconds: heard ? position : null,
      source: press.source
    }
  ]);
}

/**
 * Record skips for this account from here on, and send what an earlier visit left behind. The
 * outbox is tried again whenever the page is hidden: the last chance before it may be gone.
 * Returns a stop function.
 */
export function startSkipOutbox(userId: string): () => void {
  account = userId;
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

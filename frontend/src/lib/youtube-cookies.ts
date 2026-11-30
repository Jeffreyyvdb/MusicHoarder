import type { YouTubeCookieCheck } from '#lib/api-client.ts';

/** The API refuses more than this; say so before uploading rather than after. */
export const MAX_COOKIE_FILE_BYTES = 512 * 1024;

const DAY_MS = 86_400_000;

export class CookieFileError extends Error {}

/** The text of a dropped or picked cookies file, or a {@link CookieFileError} saying why not. */
export async function readCookieFile(file: Pick<File, 'size' | 'name' | 'text'>): Promise<string> {
  if (file.size > MAX_COOKIE_FILE_BYTES) {
    throw new CookieFileError(`${file.name} is too large to be a cookies file.`);
  }
  const text = await file.text();
  if (text.trim().length === 0) throw new CookieFileError(`${file.name} is empty.`);
  return text;
}

/** `{ date: "12 Jan 2027", relative: "in 38 days" }`, or `relative: "expired 9 days ago"`; null for a bad date. */
export function describeExpiry(
  iso: string,
  now: number = Date.now()
): { date: string; relative: string } | null {
  const at = new Date(iso);
  if (Number.isNaN(at.getTime())) return null;
  const date = at.toLocaleDateString([], { day: 'numeric', month: 'short', year: 'numeric' });
  const days = Math.round((at.getTime() - now) / DAY_MS);
  if (days === 0) return { date, relative: 'today' };
  if (days > 0) return { date, relative: `in ${days} ${days === 1 ? 'day' : 'days'}` };
  const ago = -days;
  return { date, relative: `expired ${ago} ${ago === 1 ? 'day' : 'days'} ago` };
}

export type AccountSummary = { value: string; sublabel: string | undefined; problem: boolean };

/** How the Account row reads for a check: who is signed in, or what is wrong. */
export function summarizeCheck(check: YouTubeCookieCheck | null): AccountSummary {
  if (!check) return { value: 'No cookies', sublabel: undefined, problem: false };
  switch (check.state) {
    case 'signedIn': {
      const detail = [check.channelHandle, check.email].filter(Boolean).join(' · ');
      return {
        value: check.accountName ?? 'Signed in',
        sublabel: detail || undefined,
        problem: false
      };
    }
    case 'signedOut':
      return {
        value: 'Signed out',
        sublabel: 'YouTube no longer accepts these cookies. Replace them.',
        problem: true
      };
    default:
      return {
        value: 'Couldn’t check',
        sublabel: check.error ?? undefined,
        problem: false
      };
  }
}

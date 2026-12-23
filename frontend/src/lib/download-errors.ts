/**
 * The download worker's `lastError` is raw provider output (a stderr tail, an exception message).
 * Recognise the failure classes that recur and say, in one sentence, what happened and what to do
 * next; the raw text stays one tap away for anyone who needs it. Order matters: a deferred
 * provider outage ("<provider> unavailable: …") must not read as "video unavailable", and the
 * server-setup and bot-check hints win over the generic classes they often co-occur with.
 */
export type DownloadErrorSummary = { summary: string; next: string | null };

export const DOWNLOAD_ERROR_CLASSES: { test: RegExp; summary: string; next: string | null }[] = [
  {
    test: /^[\w.-]+ unavailable: /i,
    summary: "A download source couldn't be reached, so this track wasn't really tried.",
    next: 'Nothing is wrong with the track.'
  },
  {
    test: /not configured|no download provider|javascript runtime|precondition check failed|read-only file system|out of date/i,
    summary: "The server's downloader needs attention before it can fetch this.",
    next: 'Check the download setup on the server, then retry.'
  },
  {
    test: /not a bot|bot check|confirm you[’']re not/i,
    summary: 'The source asked this server to sign in (a bot check).',
    next: 'Add signed-in browser cookies on the server, then retry.'
  },
  {
    test: /age[- ]?restrict|confirm your age|inappropriate for some users/i,
    summary: 'The source is age-restricted.',
    next: "Retrying won't help without signed-in cookies on the server — or remove it."
  },
  {
    test: /not (?:made this video )?available in your country|geo[- ]?(?:restrict|block)|blocked in (?:your|the server's) (?:country|region)/i,
    summary: "The source is blocked in this server's region.",
    next: "Retrying from here won't help — remove it."
  },
  {
    test: /private video|video is private/i,
    summary: 'The source video is private.',
    next: 'Remove it, or retry if it is made public.'
  },
  {
    test: /\b429\b|too many requests|rate[- ]?limit|quota/i,
    summary: 'The source is rate-limiting this server.',
    next: 'Nothing is wrong with the track — a later retry usually works.'
  },
  {
    test: /no downloadable audio stream|requested format is not available|only images are available|po[ _]token/i,
    summary: "The source didn't offer a downloadable audio stream to this server.",
    next: 'Nothing is wrong with the track — a later retry usually works.'
  },
  {
    test: /video (?:is )?unavailable|not available|has been removed|been terminated|copyright|no longer available/i,
    summary: 'The source for this track was removed or is unavailable.',
    next: 'Retry later, or remove it.'
  },
  {
    test: /no results|no acceptable|no lossless source|candidates failed|no strictly better|not found|no resolvable|no download was found/i,
    summary: 'No source had a match for this track.',
    next: 'Retry later, or remove it.'
  },
  {
    test: /timed out|timeout|connection|network|unreachable|reset by peer/i,
    summary: 'The download timed out or lost its connection.',
    next: null
  }
];

export function describeDownloadError(raw: string): DownloadErrorSummary {
  for (const c of DOWNLOAD_ERROR_CLASSES) {
    if (c.test.test(raw)) return { summary: c.summary, next: c.next };
  }
  return { summary: 'The download failed.', next: null };
}

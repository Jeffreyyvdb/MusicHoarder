import { describe, expect, it } from 'vitest';
import { DOWNLOAD_ERROR_CLASSES, describeDownloadError } from '#lib/download-errors.ts';

describe('describeDownloadError', () => {
  it('exposes the ordered error class list', () => {
    expect(DOWNLOAD_ERROR_CLASSES.length).toBeGreaterThanOrEqual(11);
  });

  it('prioritizes deferred provider outages over generic video unavailable errors', () => {
    expect(describeDownloadError('spotiflac unavailable: video is unavailable')).toEqual({
      summary: "A download source couldn't be reached, so this track wasn't really tried.",
      next: 'Nothing is wrong with the track.'
    });
  });

  it('recognizes server setup and bot check errors ahead of generic classes', () => {
    expect(describeDownloadError('yt-dlp precondition check failed: no results')).toEqual({
      summary: "The server's downloader needs attention before it can fetch this.",
      next: 'Check the download setup on the server, then retry.'
    });
    expect(describeDownloadError('Sign in to confirm you’re not a bot')).toEqual({
      summary: 'The source asked this server to sign in (a bot check).',
      next: 'Add signed-in browser cookies on the server, then retry.'
    });
  });

  it('maps age-restricted, geo-blocked, private, rate-limited, and stream errors', () => {
    expect(describeDownloadError('Sign in to confirm your age')).toEqual({
      summary: 'The source is age-restricted.',
      next: "Retrying won't help without signed-in cookies on the server — or remove it."
    });
    expect(
      describeDownloadError('The uploader has not made this video available in your country')
    ).toEqual({
      summary: "The source is blocked in this server's region.",
      next: "Retrying from here won't help — remove it."
    });
    expect(describeDownloadError("This track is blocked in the server's region.")).toEqual({
      summary: "The source is blocked in this server's region.",
      next: "Retrying from here won't help — remove it."
    });
    expect(describeDownloadError('ERROR: Private video')).toEqual({
      summary: 'The source video is private.',
      next: 'Remove it, or retry if it is made public.'
    });
    expect(describeDownloadError('HTTP Error 429: Too Many Requests')).toEqual({
      summary: 'The source is rate-limiting this server.',
      next: 'Nothing is wrong with the track — a later retry usually works.'
    });
    expect(describeDownloadError('Requested format is not available')).toEqual({
      summary: "The source didn't offer a downloadable audio stream to this server.",
      next: 'Nothing is wrong with the track — a later retry usually works.'
    });
  });

  it('maps unavailable, no-match, timeout, and unknown errors', () => {
    expect(describeDownloadError('Video unavailable due to copyright claim')).toEqual({
      summary: 'The source for this track was removed or is unavailable.',
      next: 'Retry later, or remove it.'
    });
    expect(describeDownloadError('No acceptable candidates failed duration check')).toEqual({
      summary: 'No source had a match for this track.',
      next: 'Retry later, or remove it.'
    });
    expect(describeDownloadError('No download was found for this track.')).toEqual({
      summary: 'No source had a match for this track.',
      next: 'Retry later, or remove it.'
    });
    expect(describeDownloadError('Connection reset by peer')).toEqual({
      summary: 'The download timed out or lost its connection.',
      next: null
    });
    expect(describeDownloadError('unexpected exit code 137')).toEqual({
      summary: 'The download failed.',
      next: null
    });
  });
});

function plural(n: number, word: string): string {
  return `${n.toLocaleString()} ${word}${n === 1 ? '' : 's'}`;
}

/**
 * The wishlist subtitle's count: how many rows the view holds, named for what they are. Unfiltered
 * that is every request, finished or not, so it does not call them queued.
 */
export function wishlistCountLabel(total: number, statusLabel: string | null): string {
  return statusLabel === null
    ? plural(total, 'track')
    : `${total.toLocaleString()} ${statusLabel.toLowerCase()}`;
}

/**
 * What Retry failed did. An admin is pointed at Download now; anyone else cannot start a run and
 * needs nothing more, and is told when their request limit kept some of the failed ones back.
 */
export function retryFailedSummary(
  result: { reset: number; leftOut?: number },
  admin: boolean
): string {
  const requeued = `Requeued ${plural(result.reset, 'item')}`;
  if (admin) return `${requeued} — use “Download now” to retry.`;
  const parts = [
    result.reset > 0 ? `${requeued}. They download on the server’s next run.` : 'Nothing to retry.'
  ];
  if (result.leftOut)
    parts.push(
      `${plural(result.leftOut, 'other')} stayed failed: you have as many requests waiting as this server allows.`
    );
  return parts.join(' ');
}

/**
 * Gates the Wishlist "Download now" button on server-level download enablement as well as active
 * download state so admins cannot click it and trigger an HTTP 409 when downloads are turned off.
 */
export function isWishlistDownloadDisabled(state: {
  downloadsEnabled: boolean | null;
  triggering: boolean;
  downloadingNow: boolean;
}): boolean {
  return state.downloadsEnabled !== true || state.triggering || state.downloadingNow;
}

export type WishlistSettingsStatus = 'loading' | 'ready' | 'error';

/**
 * Explains why the Wishlist "Download now" button is unavailable. Returns `undefined` once server
 * download settings confirm downloads are enabled.
 */
export function wishlistDownloadDisabledReason(state: {
  downloadsEnabled: boolean | null;
  settingsStatus: WishlistSettingsStatus;
}): string | undefined {
  if (state.downloadsEnabled === true) return undefined;
  if (state.settingsStatus === 'error') {
    return "Couldn't verify download settings. Retry in Downloads.";
  }
  if (state.settingsStatus === 'loading') {
    return 'Checking download settings…';
  }
  if (state.downloadsEnabled === false) {
    return 'Wishlist downloads are turned off in server configuration.';
  }
  return undefined;
}

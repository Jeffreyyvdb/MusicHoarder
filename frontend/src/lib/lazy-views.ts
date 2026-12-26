/**
 * Views the first paint does not need, each with one loader. The overlay that shows a view and the
 * controls that open it share the loader, so a control can fetch the chunk before it is pressed.
 */
export const loadAccountPanel = () => import('#lib/components/v2/AccountPanel.svelte');
export const loadAccountSheet = () => import('#lib/components/v2/AccountSheet.svelte');
export const loadAddFromUrlDialog = () => import('#lib/components/v2/AddFromUrlDialog.svelte');
export const loadUploadAudioDialog = () => import('#lib/components/v2/UploadAudioDialog.svelte');
export const loadCommandPalette = () => import('#lib/components/CommandPalette.svelte');
export const loadRowActionSheet = () =>
  import('#lib/components/ui/row-action-menu/RowActionSheet.svelte');
export const loadSongDetail = () => import('#lib/components/v2/SongDetailHost.svelte');
export const loadToaster = () => import('#lib/components/ui/sonner/sonner.svelte');

type ViewLoader = () => Promise<unknown>;

/** Fetches views ahead of use. A failure is left for the overlay, which retries and reports it. */
export function prefetchViews(...loaders: ViewLoader[]): void {
  for (const load of loaders) load().catch(() => {});
}

/**
 * Handlers for a control that opens lazy views: fetch them once the control is pointed at, touched
 * or focused. A touch fires `pointerenter` as the finger lands, ahead of the click.
 */
export function prefetchOnIntent(...loaders: ViewLoader[]) {
  const prefetch = () => prefetchViews(...loaders);
  return { onpointerenter: prefetch, onfocus: prefetch };
}

/** Runs `fn` when the main thread is next idle, or after `timeoutMs`. Returns a cancel function. */
export function whenIdle(fn: () => void, timeoutMs = 2000): () => void {
  // Safari has no requestIdleCallback.
  if (typeof requestIdleCallback !== 'function') {
    const timer = setTimeout(fn, 200);
    return () => clearTimeout(timer);
  }
  const handle = requestIdleCallback(fn, { timeout: timeoutMs });
  return () => cancelIdleCallback(handle);
}

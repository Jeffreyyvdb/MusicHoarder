export const PLAYLIST_PAGE_SIZE = 150;

/**
 * Tracks how many rows of a playlist are currently rendered and resets back to one page whenever
 * the active reset key (playlist id, search query, sort key, or sort direction) changes so long
 * scroll depths do not carry across playlists or view changes.
 */
export function createPlaylistPagination(
  getResetKey: () => number | string,
  pageSize = PLAYLIST_PAGE_SIZE
) {
  let state = $state({ key: getResetKey(), shown: pageSize });
  const shown = $derived(state.key === getResetKey() ? state.shown : pageSize);

  return {
    get shown() {
      return shown;
    },
    loadMore() {
      const currentKey = getResetKey();
      const base = state.key === currentKey ? state.shown : pageSize;
      state = { key: currentKey, shown: base + pageSize };
    }
  };
}

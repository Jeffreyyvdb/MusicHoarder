export const PLAYLIST_PAGE_SIZE = 150;

/**
 * Tracks how many rows of a playlist are currently rendered and resets back to one page whenever
 * the active playlist `id` changes so long scroll depths do not carry across playlists.
 */
export function createPlaylistPagination(getId: () => number, pageSize = PLAYLIST_PAGE_SIZE) {
  let state = $state({ id: getId(), shown: pageSize });
  const shown = $derived(state.id === getId() ? state.shown : pageSize);

  return {
    get shown() {
      return shown;
    },
    loadMore() {
      const currentId = getId();
      const base = state.id === currentId ? state.shown : pageSize;
      state = { id: currentId, shown: base + pageSize };
    }
  };
}

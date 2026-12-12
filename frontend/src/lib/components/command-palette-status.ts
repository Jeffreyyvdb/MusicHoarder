export type CatalogStatusState =
  | { status: 'loading' }
  | { status: 'error'; message: string }
  | {
      status: 'ready';
      artists: readonly unknown[];
      albums: readonly unknown[];
      tracks: readonly unknown[];
    };

export function commandPaletteLabel(canSearchCatalog: boolean): string {
  return canSearchCatalog
    ? 'Search playlists, tracks, albums, artists, pages, or catalog'
    : 'Search playlists, tracks, albums, artists, or pages';
}

export function catalogPaletteStatus(search: CatalogStatusState, query: string): string {
  if (search.status === 'loading') return `Searching catalog for “${query}”…`;
  if (search.status === 'error') return search.message;
  const total = search.artists.length + search.albums.length + search.tracks.length;
  if (total === 0) return `Nothing in the catalog for “${query}”.`;
  return `${total} catalog ${total === 1 ? 'result' : 'results'} for “${query}”.`;
}

export function commandPaletteStatus(state: {
  open: boolean;
  query: string;
  hasQuery: boolean;
  catalogShown: boolean;
  catalogStatus: string;
  loading: boolean;
  libraryError?: string | null;
  hasResults: boolean;
  offersCatalog: boolean;
}): string {
  if (!state.open || !state.hasQuery) return '';
  if (state.catalogShown) return state.catalogStatus;
  if (state.loading) return 'Loading library…';
  if (state.libraryError) return state.libraryError;
  if (!state.hasResults && !state.offersCatalog) return `No results for “${state.query}”.`;
  return '';
}

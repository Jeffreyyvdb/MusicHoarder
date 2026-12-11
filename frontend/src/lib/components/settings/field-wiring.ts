/**
 * Pure ARIA wiring and client-side validation helpers shared by settings forms.
 */

export type GrantScope = 'album' | 'artist' | 'library';

export type FieldRowContext = {
  describedBy: string | undefined;
  invalid: true | undefined;
  hintId: string;
  errorId: string;
};

/** Joins non-empty element IDs into an `aria-describedby` value, or `undefined` when empty. */
export function joinDescribedBy(...ids: (string | false | null | undefined)[]): string | undefined {
  const tokens = ids
    .filter((id): id is string => typeof id === 'string')
    .map((id) => id.trim())
    .filter(Boolean);
  return tokens.length > 0 ? tokens.join(' ') : undefined;
}

/** Normalizes a single error string or list of errors into trimmed, non-empty messages. */
export function normalizeFieldErrors(error: string | string[] | null | undefined): string[] {
  if (!error) return [];
  const items = Array.isArray(error) ? error : [error];
  return items.map((item) => item.trim()).filter(Boolean);
}

/** Validates the required Artist / Album inputs for a PeopleCard share grant. */
export function validateGrantFields(
  scope: GrantScope,
  artist: string,
  album: string
): { artistError: string | null; albumError: string | null } {
  const artistError = scope !== 'library' && !artist.trim() ? 'Enter the artist name.' : null;
  const albumError = scope === 'album' && !album.trim() ? 'Enter the album title.' : null;
  return { artistError, albumError };
}

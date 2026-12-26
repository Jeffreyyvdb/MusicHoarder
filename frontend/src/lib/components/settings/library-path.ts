/** What the Settings card for library paths offers, and how it lays out paths. */

export type PathPreset = {
  id: string;
  label: string;
  example: string;
  template: string;
};

/** @param defaultTemplate - What the server writes unless told otherwise */
export function pathPresets(defaultTemplate: string): PathPreset[] {
  return [
    {
      id: 'default',
      label: 'Track number and title',
      example: '2024 - Album/01 - Title.flac',
      template: defaultTemplate
    },
    {
      id: 'title',
      label: 'Title only',
      example: '2024 - Album/Title.flac',
      template: '{albumartist}/[{year} - ]{album}/{title}'
    },
    {
      id: 'year-last',
      label: 'Year after the album',
      example: 'Album (2024)/01 - Title.flac',
      template: '{albumartist}/{album}[ ({year})]/[[{disc}-]{track} - ]{title}'
    }
  ];
}

/** Values that some tracks miss go in with the brackets they need. */
export const PLACEHOLDERS: readonly { label: string; insert: string }[] = [
  { label: 'Album artist', insert: '{albumartist}' },
  { label: 'Album', insert: '{album}' },
  { label: 'Year', insert: '[{year} - ]' },
  { label: 'Disc', insert: '[{disc}-]' },
  { label: 'Track number', insert: '[{track} - ]' },
  { label: 'Title', insert: '{title}' },
  { label: 'Track artist', insert: '{artist}' },
  { label: 'New folder', insert: '/' }
];

/** Puts `insert` in place of the selected text, and says where the cursor goes. */
export function insertAt(
  text: string,
  insert: string,
  start: number,
  end: number
): { text: string; cursor: number } {
  return {
    text: text.slice(0, start) + insert + text.slice(end),
    cursor: start + insert.length
  };
}

/** Groups paths by their folder, in the order given. */
export function byFolder(paths: readonly string[]): { folder: string; files: string[] }[] {
  const folders = new Map<string, string[]>();
  for (const path of paths) {
    const slash = path.lastIndexOf('/');
    const folder = path.slice(0, Math.max(slash, 0));
    const files = folders.get(folder) ?? [];
    files.push(path.slice(slash + 1));
    folders.set(folder, files);
  }
  return [...folders].map(([folder, files]) => ({ folder, files }));
}

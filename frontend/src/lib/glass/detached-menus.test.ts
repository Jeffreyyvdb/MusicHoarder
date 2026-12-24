import { describe, expect, it } from 'vitest';

const sources = import.meta.glob<string>('/src/{lib,routes}/**/*.svelte', {
  query: '?raw',
  import: 'default',
  eager: true
});

/** Each menu in a file, from its Root to its Content tag's own attributes. */
const menus = (source: string) =>
  [
    ...source.matchAll(
      /<(?:DropdownMenu\.Root|LazyDropdownMenu)\b[\s\S]*?<DropdownMenu\.Content\b[^>]*/g
    )
  ].map(([m]) => m);

/** A menu that opens at a point: its trigger is a hidden speck, or it is handed an anchor. */
const opensAtPoint = (menu: string) =>
  /<span\s+\{\.\.\.props\}[^>]*aria-hidden="true"/.test(menu) || menu.includes('customAnchor');

describe('menus that open at a point', () => {
  const found = Object.entries(sources).flatMap(([path, source]) =>
    menus(source)
      .filter(opensAtPoint)
      .map((menu) => ({ path, menu }))
  );

  it('are found in the mini player, the library and the track rows', () => {
    const paths = found.map(({ path }) => path).join(' ');
    for (const name of ['MiniPlayer', 'RowActionMenuShell', 'YourLibraryV2', 'LibraryAlbumsGridV2'])
      expect(paths).toContain(name);
  });

  it.each(found)(
    '$path passes `detached`, or the Glass theme grows its list out of a trigger that is not there',
    ({ menu }) => {
      expect(menu.slice(menu.indexOf('<DropdownMenu.Content'))).toMatch(/\bdetached\b/);
    }
  );
});

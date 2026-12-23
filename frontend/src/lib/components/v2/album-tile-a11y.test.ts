import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { AlbumStatusInfo, AlbumSummary } from '#lib/api-client.ts';
import LibraryAlbumsGridV2 from './LibraryAlbumsGridV2.svelte';
import { albumTileAccessibleName, badgeFor, type Badge } from './album-tile-a11y.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({ updated: { check: async () => false } }));

function makeAlbum(overrides: Partial<AlbumSummary> = {}): AlbumSummary {
  const title = overrides.title ?? 'Circles';
  const artist = overrides.artist ?? 'Mac Miller';
  const key = overrides.key ?? `${artist}/${title}`;
  return {
    key,
    folderKeys: overrides.folderKeys ?? [key],
    nameKey: overrides.nameKey ?? `${artist.toLowerCase()}::${title.toLowerCase()}`,
    title,
    artist,
    year: 'year' in overrides ? (overrides.year ?? null) : 2020,
    trackCount: 12,
    durationSeconds: 2900,
    byteSize: 120_000_000,
    genre: null,
    label: null,
    catalogNumber: null,
    upc: null,
    releaseDate: null,
    musicBrainzReleaseId: null,
    coverSongId: null,
    addedAtUtc: null,
    playCount: 0,
    trackIds: [],
    coverUrl: null,
    songs: [],
    ...overrides
  };
}

describe('album-tile-a11y helpers', () => {
  it('resolves wrong and localOnly badges with Wrong taking precedence', () => {
    const album = makeAlbum({ title: 'Blond', artist: 'Frank Ocean' });
    const key = 'frank ocean::blond';

    expect(badgeFor(album, undefined)).toBeNull();
    expect(
      badgeFor(album, new Map([[key, { status: 'linked', providers: ['Spotify'], verdict: null }]]))
    ).toBeNull();

    expect(
      badgeFor(album, new Map([[key, { status: 'localOnly', providers: [], verdict: null }]]))
    ).toEqual({
      kind: 'localOnly',
      label: 'Local only — not on any provider'
    });

    expect(
      badgeFor(album, new Map([[key, { status: 'localOnly', providers: [], verdict: 'Wrong' }]]))
    ).toEqual({
      kind: 'wrong',
      label: 'Likely wrong album — AI flagged the match'
    });
  });

  it('composes accessible names starting with visible text and normalizing missing fields', () => {
    expect(albumTileAccessibleName(makeAlbum())).toBe('Circles, Mac Miller, 2020');

    expect(albumTileAccessibleName(makeAlbum({ year: null }))).toBe('Circles, Mac Miller');

    expect(albumTileAccessibleName(makeAlbum({ year: 0 }))).toBe('Circles, Mac Miller');

    expect(albumTileAccessibleName(makeAlbum({ artist: '   ', year: 2020 }))).toBe('Circles, 2020');

    expect(albumTileAccessibleName(makeAlbum({ artist: '', year: null }))).toBe('Circles');
  });

  it('appends edition counts and badge labels in order', () => {
    const wrongBadge: Badge = {
      kind: 'wrong',
      label: 'Likely wrong album — AI flagged the match'
    };
    const localBadge: Badge = {
      kind: 'localOnly',
      label: 'Local only — not on any provider'
    };

    expect(albumTileAccessibleName(makeAlbum({ folderKeys: ['k1', 'k2'] }))).toBe(
      'Circles, Mac Miller, 2020, 2 editions'
    );

    expect(albumTileAccessibleName(makeAlbum(), wrongBadge)).toBe(
      'Circles, Mac Miller, 2020, Likely wrong album — AI flagged the match'
    );

    expect(albumTileAccessibleName(makeAlbum({ year: null }), localBadge)).toBe(
      'Circles, Mac Miller, Local only — not on any provider'
    );

    expect(albumTileAccessibleName(makeAlbum({ folderKeys: ['k1', 'k2', 'k3'] }), wrongBadge)).toBe(
      'Circles, Mac Miller, 2020, 3 editions, Likely wrong album — AI flagged the match'
    );
  });
});

describe('LibraryAlbumsGridV2 SSR accessible names', () => {
  it('renders complete anchor aria-labels and decorative corner dots across album states', () => {
    const normal = makeAlbum({
      key: 'normal',
      title: 'Blond',
      artist: 'Frank Ocean',
      year: 2016
    });
    const wrong = makeAlbum({
      key: 'wrong',
      title: 'Wrong Match',
      artist: 'Artist A',
      year: 2019
    });
    const localOnly = makeAlbum({
      key: 'local',
      title: 'Demo Tape',
      artist: 'Artist B',
      year: null
    });
    const multiEdition = makeAlbum({
      key: 'multi',
      title: 'Circles',
      artist: 'Mac Miller',
      year: 2020,
      folderKeys: ['f1', 'f2']
    });
    const combined = makeAlbum({
      key: 'combined',
      title: 'Bootleg Live',
      artist: 'Artist C',
      year: 2022,
      folderKeys: ['c1', 'c2', 'c3']
    });

    const statuses = new Map<string, AlbumStatusInfo>([
      ['artist a::wrong match', { status: 'linked', providers: ['Spotify'], verdict: 'Wrong' }],
      ['artist b::demo tape', { status: 'localOnly', providers: [], verdict: null }],
      ['artist c::bootleg live', { status: 'localOnly', providers: [], verdict: 'Wrong' }]
    ]);

    const rendered = render(LibraryAlbumsGridV2, {
      props: {
        albums: [normal, wrong, localOnly, multiEdition, combined],
        statuses,
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });

    expect(rendered.body).toContain('aria-label="Blond, Frank Ocean, 2016"');
    expect(rendered.body).toContain(
      'aria-label="Wrong Match, Artist A, 2019, Likely wrong album — AI flagged the match"'
    );
    expect(rendered.body).toContain(
      'aria-label="Demo Tape, Artist B, Local only — not on any provider"'
    );
    expect(rendered.body).toContain('aria-label="Circles, Mac Miller, 2020, 2 editions"');
    expect(rendered.body).toContain(
      'aria-label="Bootleg Live, Artist C, 2022, 3 editions, Likely wrong album — AI flagged the match"'
    );

    // Visual corner dots are decorative and keep pointer tooltips without role="img".
    expect(rendered.body).not.toContain('role="img"');
    expect(rendered.body).toContain(
      'aria-hidden="true" title="Likely wrong album — AI flagged the match"'
    );
    expect(rendered.body).toContain('aria-hidden="true" title="Local only — not on any provider"');
  });

  it('exposes status badges and edition counts on unbuilt placeholder tiles beyond FIRST_FILL', () => {
    const filler = Array.from({ length: 36 }, (_, idx) =>
      makeAlbum({
        key: `filler-${idx}`,
        title: `Album ${idx}`,
        artist: `Artist ${idx}`,
        year: 2000 + idx
      })
    );
    const deferredTile = makeAlbum({
      key: 'deferred-37',
      title: 'Deep Cut',
      artist: 'Late Artist',
      year: 2024,
      folderKeys: ['d1', 'd2']
    });

    const statuses = new Map<string, AlbumStatusInfo>([
      ['late artist::deep cut', { status: 'localOnly', providers: [], verdict: null }]
    ]);

    const rendered = render(LibraryAlbumsGridV2, {
      props: {
        albums: [...filler, deferredTile],
        statuses,
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });

    expect(rendered.body).toContain('data-album-key="deferred-37"');
    expect(rendered.body).toContain(
      'aria-label="Deep Cut, Late Artist, 2024, 2 editions, Local only — not on any provider"'
    );
    // The 37th tile is unbuilt (!filled), so its hover Play button is not rendered yet.
    expect(rendered.body).not.toContain('aria-label="Play Deep Cut"');
  });

  it('renders complete aria-labels in shelf layout as well', () => {
    const shelfAlbum = makeAlbum({
      key: 'shelf-1',
      title: 'Unreleased Sessions',
      artist: 'Shelf Artist',
      year: 2023,
      folderKeys: ['s1', 's2']
    });
    const statuses = new Map<string, AlbumStatusInfo>([
      ['shelf artist::unreleased sessions', { status: 'localOnly', providers: [], verdict: null }]
    ]);

    const rendered = render(LibraryAlbumsGridV2, {
      props: {
        albums: [shelfAlbum],
        statuses,
        layout: 'shelf',
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });

    expect(rendered.body).toContain(
      'aria-label="Unreleased Sessions, Shelf Artist, 2023, 2 editions, Local only — not on any provider"'
    );
    expect(rendered.body).not.toContain('role="img"');
  });

  it('renders More actions button on built tiles only when menu is enabled, in grid and shelf layouts', () => {
    const filler = Array.from({ length: 36 }, (_, idx) =>
      makeAlbum({
        key: `filler-${idx}`,
        title: `Album ${idx}`,
        artist: `Artist ${idx}`,
        year: 2000 + idx
      })
    );
    const deferredTile = makeAlbum({
      key: 'deferred-37',
      title: 'Deep Cut',
      artist: 'Late Artist',
      year: 2024
    });

    const gridWithMenu = render(LibraryAlbumsGridV2, {
      props: {
        albums: [...filler, deferredTile],
        menu: true,
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });

    expect(gridWithMenu.body).toContain('aria-label="More actions for Album 0"');
    expect(gridWithMenu.body).toContain('aria-haspopup="menu"');
    expect(gridWithMenu.body).toContain('aria-expanded="false"');
    // Unbuilt tile beyond FIRST_FILL does not mount the More actions button yet.
    expect(gridWithMenu.body).not.toContain('aria-label="More actions for Deep Cut"');

    // Never nested inside <a> and never hidden on coarse pointers.
    const moreButtonMatch = gridWithMenu.body.match(
      /<button[^>]*aria-label="More actions for Album 0"[^>]*>/
    );
    expect(moreButtonMatch?.[0]).toContain('size-9');
    expect(moreButtonMatch?.[0]).not.toContain('pointer-coarse:hidden');

    const gridWithoutMenu = render(LibraryAlbumsGridV2, {
      props: {
        albums: [filler[0]],
        menu: false,
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });
    expect(gridWithoutMenu.body).not.toContain('aria-label="More actions for Album 0"');

    const shelfWithMenu = render(LibraryAlbumsGridV2, {
      props: {
        albums: [deferredTile],
        layout: 'shelf',
        menu: true,
        hrefFor: (a: AlbumSummary) => `/library?album=${encodeURIComponent(a.key)}`
      }
    });
    expect(shelfWithMenu.body).toContain('aria-label="More actions for Deep Cut"');
    expect(shelfWithMenu.body).toContain('aria-haspopup="menu"');
  });
});

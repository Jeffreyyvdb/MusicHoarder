import { describe, expect, it } from 'vitest';
import type { ApiSong, CatalogTrack } from '#lib/api-client.ts';
import { buildOwnedIndex } from '#lib/catalog-match.ts';
import { catalogFailure } from '#lib/catalog-page.svelte.ts';
import { catalogQueueEntry, totalSeconds } from '#lib/catalog-queue.ts';
import {
  catalogPlayerSong,
  isCatalogId,
  isCatalogSong,
  isCatalogSongId
} from '#lib/catalog-song.ts';
import { ApiError } from '#lib/api-client.ts';
import { tracksSkips } from '#lib/skip-outbox.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

const track = (overrides: Partial<CatalogTrack> = {}): CatalogTrack => ({
  deezerId: '3135556',
  title: 'Harder, Better, Faster, Stronger',
  artist: 'Daft Punk',
  album: 'Discovery',
  durationMs: 224_000,
  coverUrl: 'https://cdn.example/cover.jpg',
  explicit: false,
  hasPreview: true,
  wishlistStatus: null,
  ...overrides
});

describe('a catalog track as a player entry', () => {
  it('streams from the catalog route under an id no library song can have', () => {
    expect(catalogPlayerSong(track())).toEqual({
      id: -3135556,
      title: 'Harder, Better, Faster, Stronger',
      artist: 'Daft Punk',
      streamUrl: '/api/mh/api/catalog/full/3135556',
      coverUrl: 'https://cdn.example/cover.jpg',
      album: 'Discovery',
      catalogId: '3135556'
    });
  });

  it('is told from a library song by its mark, and its id by its sign', () => {
    const entry = catalogPlayerSong(track());
    const library: PlayerSong = {
      id: 7,
      title: 'T',
      artist: 'A',
      streamUrl: '/api/mh/songs/7/stream'
    };
    expect(isCatalogSong(entry)).toBe(true);
    expect(isCatalogSong(library)).toBe(false);
    expect(isCatalogSongId(entry.id)).toBe(true);
    expect(isCatalogSongId(library.id)).toBe(false);
    expect(isCatalogSongId(null)).toBe(false);
  });

  it('is not a song a Next is recorded as a skip of', () => {
    const entry = catalogPlayerSong(track());
    expect(tracksSkips(entry)).toBe(false);
  });
});

describe('isCatalogId', () => {
  it('takes digits only, short enough to be an exact number', () => {
    expect(isCatalogId('3135556')).toBe(true);
    expect(isCatalogId('0')).toBe(true);
    for (const value of ['', '12a', '-5', '1.5', ' 12', '1234567890123456', 12, null, undefined]) {
      expect(isCatalogId(value), String(value)).toBe(false);
    }
  });
});

describe('a catalog list as a queue', () => {
  const row = {
    id: 42,
    fileName: 'hbfs.flac',
    title: 'Harder Better Faster Stronger',
    artist: 'Daft Punk',
    extension: '.flac'
  } as ApiSong;

  it('plays the library row of a track the account already has', () => {
    const entry = catalogQueueEntry(track(), buildOwnedIndex([row]));
    expect(entry).toMatchObject({ id: 42, streamUrl: '/api/mh/songs/42/stream' });
    expect(isCatalogSong(entry)).toBe(false);
  });

  it('streams a track the account does not have', () => {
    const entry = catalogQueueEntry(
      track({ deezerId: '9', title: 'Aerodynamic' }),
      buildOwnedIndex([row])
    );
    expect(entry).toMatchObject({ id: -9, catalogId: '9' });
  });

  it('adds up a tracklist in whole seconds', () => {
    expect(totalSeconds([{ durationMs: 224_400 }, { durationMs: 200_400 }])).toBe(425);
    expect(totalSeconds([])).toBe(0);
  });
});

describe('a catalog read that failed', () => {
  it('is a missing page for an id the catalog does not have', () => {
    expect(catalogFailure(new ApiError('Not found', 'not_found', 404))).toEqual({
      status: 'missing'
    });
  });

  it('says the catalog is off when the provider is', () => {
    expect(catalogFailure(new ApiError('Off', 'provider_disabled', 503))).toEqual({
      status: 'error',
      message: 'The catalog is switched off on this server.'
    });
  });

  it('is an error to retry otherwise', () => {
    for (const err of [
      new ApiError('Bad gateway', 'catalog_unavailable', 502),
      new TypeError('Load failed')
    ]) {
      expect(catalogFailure(err)).toEqual({
        status: 'error',
        message: 'The catalog is not answering right now.'
      });
    }
  });
});

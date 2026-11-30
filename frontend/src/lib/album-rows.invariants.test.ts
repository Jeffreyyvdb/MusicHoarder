import { describe, expect, it } from 'vitest';
import { buildDisplayRows } from './album-rows';
import { electFolderCovers, type AlbumTracklist, type ApiSong } from './api-client';

function* sequencesUpTo<T>(items: readonly T[], maxLength: number): Generator<T[]> {
  yield [];
  let layer: T[][] = [[]];
  for (let n = 1; n <= maxLength; n++) {
    const next: T[][] = [];
    for (const prefix of layer) for (const item of items) next.push([...prefix, item]);
    yield* next;
    layer = next;
  }
}

describe('buildDisplayRows over owned lists of 0-4 songs with ids from {1,2,3} (repeats allowed) × no tracklist or 0-4 canonical tracks owning one of {none,1,2,3,4}', () => {
  const ownedLists = [...sequencesUpTo([1, 2, 3], 4)].map((ids) =>
    ids.map((id) => ({ id, fileName: `${id}.flac`, trackNumber: id }) as ApiSong)
  );
  const tracklists: (AlbumTracklist | null)[] = [
    null,
    ...[...sequencesUpTo([null, 1, 2, 3, 4], 4)].map(
      (owners) =>
        ({
          tracks: owners.map((ownedSongId, i) => ({
            id: 100 + i,
            discNumber: 1,
            trackNumber: (i % 2) + 1,
            title: `T${i}`,
            durationMs: null,
            isContested: false,
            ownedSongId
          }))
        }) as unknown as AlbumTracklist
    )
  ];

  it('gives every row a unique key, shows every owned song exactly once, and keeps one row per canonical track', () => {
    const bad: unknown[] = [];
    for (const owned of ownedLists)
      for (const tracklist of tracklists) {
        const rows = buildDisplayRows(owned, tracklist);
        const keys = rows.map((r) => r.key);
        const ownedIds = rows.flatMap((r) => (r.kind === 'owned' ? [r.song.id] : []));
        const distinctOwned = [...new Set(owned.map((s) => s.id))].toSorted();
        const canonicalRows = tracklist ? rows.slice(0, tracklist.tracks.length) : [];
        const ok =
          new Set(keys).size === keys.length &&
          ownedIds.toSorted().join(',') === distinctOwned.join(',') &&
          (!tracklist ||
            (rows.length ===
              tracklist.tracks.length +
                distinctOwned.length -
                canonicalRows.filter((r) => r.kind === 'owned').length &&
              canonicalRows.every(
                (r, i) =>
                  (r.kind === 'owned' && r.song.id === tracklist.tracks[i].ownedSongId) ||
                  r.kind === 'missing'
              )));
        if (!ok)
          bad.push({
            owned: owned.map((s) => s.id),
            tracklist: tracklist?.tracks.map((t) => t.ownedSongId),
            keys
          });
      }
    expect(bad, 'unique keys; owned ids shown exactly once; canonical slots preserved').toEqual([]);
  });
});

describe('electFolderCovers over every list of 0-3 songs drawn from 20 row shapes', () => {
  type Shape = {
    folder: 'A' | 'B';
    art: boolean;
    video: boolean;
    released: boolean;
    excluded: null | 'unbuilt' | 'shared' | 'deleted' | 'in-place';
  };
  const shapes: Shape[] = [];
  for (const folder of ['A', 'B'] as const)
    for (const art of [true, false])
      for (const video of [false, true])
        for (const released of [true, false])
          shapes.push({ folder, art, video, released, excluded: null });
  for (const excluded of ['unbuilt', 'shared', 'deleted', 'in-place'] as const)
    shapes.push({ folder: 'A', art: true, video: false, released: true, excluded });

  function songOf(shape: Shape, id: number): ApiSong {
    const destinationPath = `/music/library/${shape.folder}/${id}.flac`;
    return {
      id,
      fileName: `${id}.flac`,
      sourcePath: shape.excluded === 'in-place' ? destinationPath : `/src/${id}.flac`,
      destinationPath,
      isBuilt: shape.excluded !== 'unbuilt',
      sharedByUserId: shape.excluded === 'shared' ? 'grantor' : undefined,
      deletedAtUtc: shape.excluded === 'deleted' ? '2026-01-01T00:00:00Z' : undefined,
      hasCoverArt: shape.art,
      hasMusicVideo: shape.video,
      releaseClassification: shape.released ? 'Released' : 'Unreleased'
    } as ApiSong;
  }

  function oracle(list: Shape[]): Map<number, number> {
    const out = new Map<number, number>();
    for (const folder of ['A', 'B'] as const) {
      const members = list
        .map((shape, i) => ({ shape, id: i + 1 }))
        .filter((m) => m.shape.excluded === null && m.shape.folder === folder);
      const standIn = members.find((m) => !m.shape.video);
      if (!standIn || !members.every((m) => m.shape.art) || !members.some((m) => m.shape.released))
        continue;
      for (const m of members) if (m.id !== standIn.id) out.set(m.id, standIn.id);
    }
    return out;
  }

  it('maps a row to the first video-free track of its own folder exactly when every built track there has art and one is released, with no chains', () => {
    const bad: unknown[] = [];
    for (const list of sequencesUpTo(shapes, 3)) {
      const songs = list.map((shape, i) => songOf(shape, i + 1));
      const got = electFolderCovers(songs);
      const want = oracle(list);
      const same =
        got.size === want.size && [...want].every(([id, standIn]) => got.get(id) === standIn);
      const noChains = [...got.values()].every((v) => !got.has(v));
      const standInsSound = [...got.values()].every((v) => {
        const s = songs[v - 1];
        return s.hasCoverArt && !s.hasMusicVideo;
      });
      if (!same || !noChains || !standInsSound) bad.push({ list, got: [...got], want: [...want] });
    }
    expect(bad, 'electFolderCovers === specification from its doc comment').toEqual([]);
  });
});

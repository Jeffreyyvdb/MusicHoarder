import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { describe, expect, it } from 'vitest';

/*
 * Exhaustive scan of every .ts and .svelte file under src/ (tests excluded) for two rules nothing
 * else enforces:
 *  - GET /songs leaves out every null-valued property (SongsEndpoints.SongsListJson,
 *    WhenWritingNull) while patchSong writes explicit nulls, so a nullable ApiSong field is
 *    compared with `== null` / `??`, never `=== null` / `!== null` / `=== undefined` / `!== undefined`;
 *  - a row's playCount / lastPlayedAtUtc go stale at the first play, so they are read through
 *    songsStore.playStatsOf, never off the row.
 * Covers property-access comparisons (`x.field === null`) and single-assignment aliases
 * (`const v = x.field; … v === null`) in the same file.
 */

const SRC = join(import.meta.dirname, '..');
const API_SONGS = readFileSync(join(SRC, 'lib/api/songs.ts'), 'utf8');

function apiSongNullableFields(): string[] {
  const start = API_SONGS.indexOf('export interface ApiSong {');
  const end = API_SONGS.indexOf('\n}', start);
  const body = API_SONGS.slice(start, end);
  return [...body.matchAll(/^\s+(\w+)\?:[^;]*\bnull\b/gm)].map((m) => m[1]);
}

function sourceFiles(dir: string): string[] {
  return readdirSync(dir).flatMap((name) => {
    const path = join(dir, name);
    if (statSync(path).isDirectory()) return sourceFiles(path);
    return /\.(ts|svelte)$/.test(name) && !name.endsWith('.test.ts') ? [path] : [];
  });
}

const FILES = sourceFiles(SRC);
const FIELDS = apiSongNullableFields();
const STRICT = String.raw`[!=]==\s*(?:null|undefined)\b`;

describe(`song fields across ${FILES.length} source files`, () => {
  it('finds the ApiSong nullable fields it scans for', () => {
    expect(FIELDS.length, 'ApiSong nullable optional fields parsed').toBeGreaterThan(40);
    expect(FIELDS).toContain('likedAtUtc');
  });

  it('never compares a nullable song field strictly with null or undefined', () => {
    const field = `(?:${FIELDS.join('|')})`;
    const direct = new RegExp(
      String.raw`[\w$?]*\.${field}\s*${STRICT}|(?:null|undefined)\s*[!=]==\s*[\w$.?]*\.${field}\b`,
      'g'
    );
    const alias = new RegExp(String.raw`(?:const|let)\s+(\w+)\s*=\s*[\w$.?]+\.${field}\s*;`, 'g');
    const hits: string[] = [];
    for (const file of FILES) {
      const text = readFileSync(file, 'utf8');
      for (const m of text.matchAll(direct)) hits.push(`${relative(SRC, file)}: ${m[0]}`);
      for (const m of text.matchAll(alias)) {
        const use = new RegExp(
          String.raw`\b${m[1]}\s*${STRICT}|(?:null|undefined)\s*[!=]==\s*${m[1]}\b`
        );
        if (use.test(text)) hits.push(`${relative(SRC, file)}: alias ${m[1]}`);
      }
    }
    const notSongs = [
      'lib/components/v2/LibraryAlbumsViewV2.svelte: albumFilter.artist !== null',
      'lib/components/v2/LibraryAlbumsViewV2.svelte: albumFilter.year !== null',
      'lib/components/v2/LibraryAlbumsViewV2.svelte: albumFilter.genre !== null',
      'lib/navigation/tab-stacks.ts: e.title === undefined'
    ];
    expect(
      hits.filter((h) => !notSongs.includes(h)),
      'nullable song fields compared with == null / ??'
    ).toEqual([]);
  });

  it("reads play counts off a row only where the reader is handed the store's stats", () => {
    const allowed = [
      'lib/api/album-order.ts: (a, b) => b.playCount',
      'lib/api/album-order.ts: a.playCount',
      'lib/api/songs.ts: (song) => song.lastPlayedAtUtc',
      'lib/library-feed.ts: song.lastPlayedAtUtc',
      'lib/library/overview-shelves.ts: (song) => song.playCount',
      'lib/stores/songs.svelte.ts: before.playCount',
      'lib/track-list-view.svelte.ts: (song) => song.playCount'
    ];
    const hits: string[] = [];
    for (const file of FILES) {
      const text = readFileSync(file, 'utf8');
      for (const m of text.matchAll(
        /(?:\(a, b\) => b|\(song\) => song|[\w$)?]+)\.(?:playCount|lastPlayedAtUtc)\b/g
      )) {
        const before = text.slice(Math.max(0, m.index - 40), m.index);
        if (
          /playStatsOf\([^)]*\)\s*$/.test(before + m[0].split('.')[0]) ||
          /^stats$/.test(m[0].split('.')[0])
        )
          continue;
        hits.push(`${relative(SRC, file)}: ${m[0]}`);
      }
    }
    expect(
      hits.filter((h) => !allowed.includes(h)),
      'row play stats read only through playStatsOf'
    ).toEqual([]);
  });

  it('reads likedAtUtc off a row only in the store and default helper accessors', () => {
    const allowed = [
      'lib/api/album-order.ts: (song) => song.likedAtUtc',
      'lib/api/songs.ts: (song) => song.likedAtUtc',
      'lib/library-feed.ts: (song: ApiSong) => song.likedAtUtc',
      'lib/stores/songs.svelte.ts: result.likedAtUtc',
      'lib/stores/songs.svelte.ts: song.likedAtUtc',
      'lib/stores/songs.svelte.ts: s.likedAtUtc',
      'lib/track-list-view.svelte.ts: (song) => song.likedAtUtc',
      'lib/track-list-view.svelte.ts: (song: ApiSong) => song.likedAtUtc',
      'lib/track-list-view.svelte.ts: (s) => Boolean(s.likedAtUtc'
    ];
    const hits: string[] = [];
    for (const file of FILES) {
      const text = readFileSync(file, 'utf8');
      for (const m of text.matchAll(
        /(?:\(song(?:: ApiSong)?\) => song|\(s\) => Boolean\(s|[\w$)?]+)\??\.likedAtUtc\b/g
      )) {
        hits.push(`${relative(SRC, file)}: ${m[0]}`);
      }
    }
    expect(
      hits.filter((h) => !allowed.includes(h)),
      'row likedAtUtc read only through likedAtOf'
    ).toEqual([]);
  });
});

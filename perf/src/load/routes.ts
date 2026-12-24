// The hot endpoints, by production traffic and tail latency, with the pool of paths each is asked
// for. A pool holds many different songs, albums and names, so no cache wins by repetition.

import type { StackConfig } from '../config.ts';
import { psql } from '../stack.ts';

export type Caller = 'owner' | 'member' | 'anonymous';

export interface Route {
  name: string;
  /** Requests a second when measured alone; the shared pass uses `sharedRate` of it. */
  rate: number;
  seconds: number;
  status: number;
  paths: string[];
  headers?: Record<string, string>;
  /** Send the `ETag` the path answers with, so the request is a revalidation. */
  revalidate?: boolean;
  /** Paths whose answer has to exist before the test starts (warm thumbnails). */
  prime?: boolean;
}

const q = encodeURIComponent;
const BUILT = `not "IsSynthetic" and "DeletedAtUtc" is null and "DestinationPath" is not null`;
/** A fixed shuffle, so every run asks for the same paths in the same order. */
const SHUFFLED = `order by md5("Id"::text)`;

export function hotRoutes(cfg: StackConfig): Route[] {
  const ids = (where: string, limit: number, offset = 0) =>
    psql(
      cfg,
      `select "Id" from "Songs" where ${BUILT} and ${where} ${SHUFFLED} limit ${limit} offset ${offset}`
    ).map((row) => row[0]!);
  const artful = ids('"HasCoverArt"', 2400);
  const artless = ids('not "HasCoverArt"', 1500);
  const songs = ids('true', 1500);
  const withoutVideo = ids(
    'not exists (select 1 from "SongMusicVideos" v where v."SongId" = "Songs"."Id")',
    1500
  );
  const withLyrics = ids('"SyncedLyrics" is not null', 1200);
  const albums = psql(
    cfg,
    `select "AlbumArtist", "Album", "Year" from "Songs" where ${BUILT}
      group by 1, 2, 3 order by md5("AlbumArtist" || "Album") limit 900`
  );
  const artists = psql(
    cfg,
    `select distinct "AlbumArtist" from "Songs" where ${BUILT} order by 1`
  ).map((row) => row[0]!);
  const playlists = psql(cfg, `select "Id" from "Playlists" order by 1`).map((row) => row[0]!);
  const artistScreens = Array.from({ length: 60 }, (_row, page) =>
    Array.from(
      { length: Math.min(60, artists.length) },
      (_, i) => artists[(page * 7 + i) % artists.length]!
    )
  );
  const albumScreens = Array.from({ length: 200 }, (_row, page) =>
    Array.from(
      { length: Math.min(40, songs.length) },
      (_, i) => songs[(page * 11 + i) % songs.length]!
    )
  );
  const br = { 'accept-encoding': 'br' };
  const range = { range: 'bytes=0-262143' };
  const light = { rate: 100, seconds: 10, status: 200 };

  return [
    {
      name: 'stream',
      rate: 100,
      seconds: 10,
      status: 206,
      headers: range,
      paths: songs.map((id) => `/songs/${id}/stream`)
    },
    {
      name: 'stream-wav',
      // Each one runs ffmpeg for half a CPU second; faster than this measures the queue for it.
      rate: 3,
      seconds: 15,
      status: 206,
      headers: range,
      paths: songs.map((id) => `/songs/${id}/stream?format=wav`)
    },
    {
      name: 'cover-warm',
      ...light,
      prime: true,
      paths: artful.slice(0, 1000).map((id) => `/songs/${id}/cover?size=400`)
    },
    {
      name: 'cover-cold',
      rate: 20,
      seconds: 15,
      status: 200,
      // A small library has no second thousand; its covers are shared with cover-warm then.
      paths: (artful.length > 1000 ? artful.slice(1000) : artful).map(
        (id, i) => `/songs/${id}/cover?size=${[128, 256, 400, 640][i % 4]}`
      )
    },
    {
      name: 'cover-none',
      ...light,
      status: 404,
      paths: artless.map((id) => `/songs/${id}/cover?size=400`)
    },
    {
      name: 'artist-image',
      ...light,
      status: 302,
      paths: artists.map((name) => `/api/artists/image?name=${q(name)}&v=2`)
    },
    {
      name: 'artist-images',
      rate: 50,
      seconds: 10,
      status: 200,
      paths: artistScreens.map((names) => `/api/artists/images?names=${names.map(q).join('%0A')}`)
    },
    {
      name: 'songs',
      rate: 10,
      seconds: 15,
      status: 200,
      headers: br,
      paths: ['/songs?includeDeleted=false']
    },
    {
      name: 'songs-unchanged',
      rate: 20,
      seconds: 15,
      status: 304,
      revalidate: true,
      headers: br,
      paths: ['/songs?includeDeleted=false']
    },
    { name: 'albums', rate: 20, seconds: 15, status: 200, headers: br, paths: ['/api/albums'] },
    {
      name: 'albums-unchanged',
      rate: 20,
      seconds: 15,
      status: 304,
      revalidate: true,
      headers: br,
      paths: ['/api/albums']
    },
    {
      name: 'album-detail',
      rate: 50,
      seconds: 10,
      status: 200,
      paths: albums.map(
        ([artist, album, year]) =>
          `/api/albums/detail?artist=${q(artist!)}&album=${q(album!)}&year=${year}`
      )
    },
    { name: 'song-detail', ...light, paths: songs.map((id) => `/songs/${id}/enrichment-detail`) },
    { name: 'lyrics', ...light, paths: withLyrics.map((id) => `/api/tracks/${id}/lyrics`) },
    {
      name: 'video-info',
      ...light,
      status: 404,
      paths: withoutVideo.map((id) => `/songs/${id}/video`)
    },
    {
      name: 'provenance',
      rate: 50,
      seconds: 10,
      status: 200,
      paths: albumScreens.map((screen) => `/api/songs/provenance?ids=${screen.join(',')}`)
    },
    {
      name: 'radio',
      rate: 20,
      seconds: 15,
      status: 200,
      paths: songs.map((id) => `/api/radio?seedSongId=${id}&limit=25`)
    },
    {
      name: 'playlist',
      rate: 40,
      seconds: 10,
      status: 200,
      paths: playlists.map((id) => `/api/playlists/${id}`)
    },
    { name: 'playlists', rate: 50, seconds: 10, status: 200, paths: ['/api/playlists/'] },
    { name: 'me', ...light, paths: ['/api/auth/me'] },
    { name: 'settings', ...light, paths: ['/api/settings/'] },
    { name: 'conversations', ...light, paths: ['/api/chat/conversations'] },
    { name: 'playback', ...light, paths: ['/api/playback/'] },
    { name: 'library-availability', ...light, paths: ['/api/enrichment/library-availability'] },
    {
      name: 'decision-counts',
      rate: 50,
      seconds: 10,
      status: 200,
      paths: ['/api/inbox/decision-counts']
    },
    {
      name: 'quality-progress',
      rate: 50,
      seconds: 10,
      status: 200,
      paths: ['/api/quality/progress']
    },
    { name: 'overview', rate: 40, seconds: 10, status: 200, paths: ['/overview'] },
    { name: 'stats', rate: 40, seconds: 10, status: 200, paths: ['/stats'] },
    { name: 'storage', rate: 50, seconds: 10, status: 200, paths: ['/storage'] }
  ];
}

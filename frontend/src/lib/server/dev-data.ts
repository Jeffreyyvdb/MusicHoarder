/**
 * Dev-only stress data for the library (`?data=worst`, the "Demo / Worst case / …" switch).
 *
 * Demo libraries are kind: every title fits a row, every album has a cover, every count is plural.
 * This rewrites the two library responses (`/songs`, `/api/albums`) at the proxy — the same boundary
 * real data crosses — with values a real library produces: a 400-character album title, an artist
 * credit with five features, a song with no tags, a cover that 404s, a play count in the thousands.
 * Nothing here runs outside `vite dev`: the proxy only calls it when `dev` is true.
 */

export const DEV_DATASETS = ['demo', 'worst', 'empty', 'one', 'huge'] as const;
export type DevDataset = (typeof DEV_DATASETS)[number];

export const DEV_DATA_COOKIE = 'mh-dev-data';

export function devDatasetFrom(cookieHeader: string | null): DevDataset {
  const match = /(?:^|;\s*)mh-dev-data=([a-z]+)/.exec(cookieHeader ?? '');
  const value = match?.[1] as DevDataset | undefined;
  return value && DEV_DATASETS.includes(value) ? value : 'demo';
}

/** A song id from a cloned row (the "huge" set) maps back onto the real song it copies. */
const CLONE_STRIDE = 1_000_000;
/** Cover requests for these ids answer 404, as a missing file on the share does. */
const BROKEN_COVER_IDS = new Set<number>();

export function devRewritePath(path: string): { path: string; status?: number } {
  const match = /^songs\/(\d+)(\/.*)?$/.exec(path);
  if (!match) return { path };
  const id = Number(match[1]);
  if (match[2]?.startsWith('/cover') && BROKEN_COVER_IDS.has(id)) return { path, status: 404 };
  return id >= CLONE_STRIDE ? { path: `songs/${id % CLONE_STRIDE}${match[2] ?? ''}` } : { path };
}

export function isDevDataPath(path: string): boolean {
  return path === 'songs' || path === 'api/albums';
}

type Row = Record<string, unknown> & { id: number };
type Album = Record<string, unknown> & { key: string; trackIds: number[] };

const FIONA =
  "When the Pawn Hits the Conflicts He Thinks Like a King What He Knows Throws the Blows When He Goes to the Fight and He'll Win the Whole Thing 'fore He Enters the Ring There's No Body to Batter When Your Mind Is Your Might So When You Go Solo, You Hold Your Own Hand and Remember That Depth Is the Greatest of Heights and If You Know Where You Stand, Then You Know Where to Land and If You Fall It Won't Matter, Cuz You'll Know That You're Right";

/**
 * Per-row overrides, spread over the first rows of each album so every screen shows several kinds
 * of trouble at once rather than one row carrying all of it.
 */
const SONG_OVERRIDES: Partial<Row>[] = [
  {
    title: 'Pinocchio Story (Freestyle Live from Singapore) [Explicit] - 2008 Remaster',
    artist: 'Kanye West feat. Kid Cudi, Mr. Hudson, Young Jeezy, Lil Wayne & Bon Iver',
    playCount: 1284
  },
  { title: 'Llanfairpwllgwyngyllgogerychwyrndrobwllllantysiliogogogochynygofod' },
  { title: 'M', artist: '!!!' },
  { title: '坂本龍一 - 戦場のメリークリスマス', artist: '坂本龍一' },
  { title: 'Đừng Làm Trái Tim Anh Đau', artist: 'Sơn Tùng M-TP', hasCoverArt: false },
  { title: 'أنا لحبيبي', artist: 'فيروز' },
  {
    title: null,
    artist: null,
    albumArtist: null,
    year: null,
    fileName: 'Track 01 (2)_final_FINAL_master_v3_24bit_96kHz.flac',
    durationMs: null
  },
  { title: 'Dopesmoker', artist: 'Sleep', durationMs: 3_812_000, playCount: 1 },
  { title: '🦊 Fox on the Run 👩🏽‍💻', artist: 'Sweet' },
  {
    title:
      'The Disintegration Loops dlp 1.1 (Remastered) [Live at The Metropolitan Museum of Art, September 13, 2002]',
    artist: 'William Basinski'
  }
];

const ALBUM_OVERRIDES: Partial<Album>[] = [
  { title: FIONA, artist: 'Fiona Apple', playCount: 1 },
  {
    title: 'Sgt. Pepper’s Lonely Hearts Club Band (Super Deluxe Edition) [2017 Remix]',
    artist: 'The Beatles',
    coverSongId: null
  },
  { title: 'M', artist: 'Godspeed You! Black Emperor', year: null },
  {
    title: '戦場のメリークリスマス',
    artist: 'Llanfairpwllgwyngyllgogerychwyrndrobwllllantysiliogogogoch'
  }
];

function worst(songs: Row[], albums: Album[]): { songs: Row[]; albums: Album[] } {
  const patch = new Map<number, Partial<Row>>();
  const albumOf = new Map<number, Partial<Album>>();
  albums.forEach((album, i) => {
    const albumPatch = ALBUM_OVERRIDES[i % ALBUM_OVERRIDES.length];
    album.trackIds.forEach((id) => albumOf.set(id, albumPatch));
    // Each album's first rows take the song overrides in turn, offset per album.
    for (let t = 0; t < Math.min(album.trackIds.length, SONG_OVERRIDES.length); t += 2) {
      patch.set(album.trackIds[t], SONG_OVERRIDES[(t / 2 + i * 3) % SONG_OVERRIDES.length]);
    }
  });
  // The second album has art on file that the share no longer holds.
  const second = albums[1];
  if (second) for (const id of second.trackIds) BROKEN_COVER_IDS.add(id);
  const nextSongs = songs.map((song) => {
    const albumPatch = albumOf.get(song.id);
    return {
      ...song,
      ...(albumPatch ? { album: albumPatch.title, albumArtist: albumPatch.artist } : {}),
      ...patch.get(song.id)
    };
  });
  const nextAlbums = albums.map((album, i) => ({
    ...album,
    ...ALBUM_OVERRIDES[i % ALBUM_OVERRIDES.length]
  }));
  // One album of a single track: "1 song", a lone card in its shelf.
  if (nextAlbums.length > 2) {
    const last = nextAlbums.at(-1)!;
    nextAlbums.at(-1)!.trackIds = last.trackIds.slice(0, 1);
    nextAlbums.at(-1)!.trackCount = 1;
  }
  return { songs: nextSongs, albums: nextAlbums };
}

function huge(songs: Row[], albums: Album[]): { songs: Row[]; albums: Album[] } {
  const copies = Math.ceil(3000 / Math.max(1, songs.length));
  const outSongs: Row[] = [];
  const outAlbums: Album[] = [];
  for (let k = 0; k < copies; k++) {
    const shift = k * CLONE_STRIDE;
    for (const song of songs) outSongs.push({ ...song, id: song.id + shift });
    for (const album of albums) {
      const suffix = k === 0 ? '' : ` (Vol. ${k + 1})`;
      outAlbums.push({
        ...album,
        key: `${album.key}${suffix}`,
        folderKeys: [`${album.key}${suffix}`],
        nameKey: `${String(album.nameKey)}${suffix}`,
        title: `${String(album.title)}${suffix}`,
        coverSongId: album.coverSongId == null ? null : Number(album.coverSongId) + shift,
        trackIds: album.trackIds.map((id) => id + shift)
      });
    }
  }
  for (const song of outSongs) {
    const k = Math.floor(song.id / CLONE_STRIDE);
    if (k > 0) song.album = `${String(song.album)} (Vol. ${k + 1})`;
  }
  return { songs: outSongs, albums: outAlbums };
}

/** Rewrites a library response body for the chosen set; `demo` never reaches here. */
export function applyDevDataset(
  dataset: DevDataset,
  path: string,
  body: { songs?: Row[]; albums?: Album[]; count?: number },
  other: { songs?: Row[]; albums?: Album[] }
): unknown {
  const songs = body.songs ?? other.songs ?? [];
  const albums = body.albums ?? other.albums ?? [];
  let result: { songs: Row[]; albums: Album[] };
  switch (dataset) {
    case 'empty':
      result = { songs: [], albums: [] };
      break;
    case 'one': {
      const album = albums[0];
      const id = album?.trackIds[0];
      result = {
        songs: songs.filter((s) => s.id === id),
        albums: album ? [{ ...album, trackIds: [id], trackCount: 1 }] : []
      };
      break;
    }
    case 'huge':
      result = huge(songs, albums);
      break;
    default:
      result = worst(songs, albums);
  }
  return path === 'songs'
    ? { ...body, count: result.songs.length, songs: result.songs }
    : { ...body, count: result.albums.length, albums: result.albums };
}

// The contract lock: what every hot path (and the rest of the read API) answers, as the owner, as a
// member with a grant, without a session and with bad input. Recorded once from the build before a
// change and compared with the build after it. A difference means the change is wrong.
//
// What differs between two recordings of the same build (a clock, a random pick) is not part of the
// contract. It is found by recording twice, with a restart in between, and named in the lock.

import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import type { StackConfig } from '../config.ts';
import { hotRoutes, type Caller } from './routes.ts';
import { sessions } from './session.ts';

const PATHS_PER_ROUTE = 40;
const CALLERS: Caller[] = ['owner', 'member', 'anonymous'];
const KEY_HEADERS = [
  'content-type',
  'cache-control',
  'content-encoding',
  'vary',
  'location',
  'accept-ranges',
  'content-range',
  'last-modified',
  'content-disposition',
  'retry-after',
  'www-authenticate'
];

/** Reads outside the load test that share its code, and input no client should send. */
const MORE_PATHS = [
  '/songs',
  '/songs?includeDeleted=true',
  '/insights',
  '/api/history',
  '/api/listening/stats',
  '/api/library/duplicates',
  '/api/library/albums/duplicates',
  '/api/library/artists/duplicates',
  '/api/inbox/name-counts',
  '/api/enrichment/split-albums',
  '/api/quality/overview',
  '/api/artists/following',
  '/api/artists/suggestions',
  '/library/directory-tree',
  '/api/version',
  '/api/wishlist/',
  '/api/wishlist/sources',
  '/api/shares/',
  '/api/chat/people',
  '/songs/0/cover',
  '/songs/-1/cover?size=400',
  '/songs/2147483647/cover?size=400',
  '/songs/abc/cover',
  '/songs/6/cover?size=-5',
  '/songs/6/cover?size=abc',
  '/songs/7/cover?size=0',
  '/songs/7/cover?size=99999',
  '/songs/7/cover?v=stale&size=128',
  '/songs/7/cover',
  '/songs/2147483647/stream',
  '/songs/7/stream?format=nope',
  '/songs/2147483647/enrichment-detail',
  '/songs/2147483647/video',
  '/api/tracks/2147483647/lyrics',
  '/api/albums/detail',
  '/api/albums/detail?artist=Nobody&album=Nothing',
  '/api/albums/timeline',
  '/api/albums/detail?artist=%00&album=%27%3B--&year=abc',
  '/api/artists/image',
  '/api/artists/image?name=',
  '/api/artists/image?name=Nobody%20At%20All',
  '/api/artists/images',
  '/api/artists/images?names=',
  '/api/playlists/2147483647',
  '/api/playlists/abc',
  '/api/songs/provenance',
  '/api/songs/provenance?ids=',
  '/api/songs/provenance?ids=1,x,-3',
  '/api/radio',
  '/api/radio?seedSongId=2147483647',
  '/api/radio?seedSongId=7&limit=-1',
  '/songs?includeDeleted=perhaps'
];

interface Answer {
  status: number;
  headers: Record<string, string>;
  etag: 'none' | 'weak' | 'strong';
  bodyBytes: number;
  body: string;
}

export interface Contract {
  commit: string;
  recordedAt: string;
  answers: Record<string, Answer>;
  /** JSON fields (by path) and whole bodies that differ between two recordings of one build. */
  unstable: Record<string, string[]>;
}

const lockFile = (cfg: StackConfig) => join(cfg.workDir, 'contract', 'lock.json');
const sha = (data: Uint8Array | string) => createHash('sha256').update(data).digest('base64url');

interface Asked {
  key: string;
  answer: Answer;
  json: unknown;
}

async function askAll(cfg: StackConfig, only?: Set<string>): Promise<Asked[]> {
  const callers = await sessions(cfg);
  const requests: { path: string; headers: Record<string, string>; tag: string }[] = [];
  for (const route of hotRoutes(cfg)) {
    for (const path of route.paths.slice(0, PATHS_PER_ROUTE))
      requests.push({
        path,
        headers: route.headers ?? {},
        tag: route.revalidate ? 'unchanged' : ''
      });
  }
  for (const path of MORE_PATHS) requests.push({ path, headers: {}, tag: '' });

  const asked: Asked[] = [];
  const queue = CALLERS.flatMap((caller) =>
    requests.map((request) => ({ caller, ...request }))
  ).toReversed();
  const seen = new Set<string>();
  await Promise.all(
    Array.from({ length: 6 }, async () => {
      for (let next = queue.pop(); next; next = queue.pop()) {
        const { caller, path, tag } = next;
        const key = `${caller} ${path}${next.headers.range ? ' [range]' : ''}${next.headers['accept-encoding'] ? ' [br]' : ''}${tag ? ` [${tag}]` : ''}`;
        if (seen.has(key) || (only && !only.has(key))) continue;
        seen.add(key);
        const headers = { 'accept-encoding': 'identity', ...callers[caller], ...next.headers };
        const send = (extra: Record<string, string> = {}) =>
          fetch(cfg.apiUrl + path, { headers: { ...headers, ...extra }, redirect: 'manual' });
        let response = await send();
        if (tag === 'unchanged') {
          await response.arrayBuffer();
          response = await send({ 'if-none-match': response.headers.get('etag') ?? '"none"' });
        }
        // fetch has undone any compression: the lock is on what the client reads, and the
        // content-encoding header above it says how it travelled.
        const bytes = new Uint8Array(await response.arrayBuffer());
        const etag = response.headers.get('etag');
        let json: unknown;
        if (response.headers.get('content-type')?.includes('json') && bytes.length)
          json = JSON.parse(new TextDecoder().decode(bytes));
        asked.push({
          key,
          json,
          answer: {
            status: response.status,
            headers: Object.fromEntries(
              KEY_HEADERS.flatMap((name) => {
                const value = response.headers.get(name);
                return value == null ? [] : [[name, value]];
              })
            ),
            // The lists' tags name the process that made them, so only their kind can be compared.
            etag: etag == null ? 'none' : etag.startsWith('W/') ? 'weak' : 'strong',
            bodyBytes: bytes.length,
            body: sha(bytes)
          }
        });
      }
    })
  );
  return asked;
}

/** Paths of the fields two JSON values differ in, with array positions folded into `[]`. */
export function differingFields(a: unknown, b: unknown, at = '$'): string[] {
  if (Object.is(a, b)) return [];
  if (Array.isArray(a) && Array.isArray(b) && a.length === b.length)
    return [...new Set(a.flatMap((item, i) => differingFields(item, b[i], `${at}[]`)))];
  if (
    a &&
    b &&
    typeof a === 'object' &&
    typeof b === 'object' &&
    !Array.isArray(a) &&
    !Array.isArray(b)
  ) {
    const [x, y] = [a as Record<string, unknown>, b as Record<string, unknown>];
    if (Object.keys(x).join() !== Object.keys(y).join()) return [at];
    return [
      ...new Set(Object.keys(x).flatMap((key) => differingFields(x[key], y[key], `${at}.${key}`)))
    ];
  }
  return [at];
}

/**
 * A resized cover is generated on demand and its Last-Modified is the moment that happened, so two
 * runs of one build differ. The header has to be there; its value says nothing about the answer.
 */
function withoutGeneratedTime(answer: Answer): Answer {
  const { 'last-modified': modified, ...headers } = answer.headers;
  return modified && headers['content-type'] === 'image/webp'
    ? { ...answer, headers: { ...headers, 'last-modified': '<generated>' } }
    : answer;
}

/** Says "computing" until a measurement in the background ends, so its body depends on when it is asked. */
const MEASURED_LATER = ' /storage';

/** The body's hash with the unstable fields left out. */
export function maskedHash(json: unknown, unstable: string[]): string {
  const masked = new Set(unstable);
  const strip = (value: unknown, at: string): unknown => {
    if (masked.has(at)) return '<unstable>';
    if (Array.isArray(value)) return value.map((item) => strip(item, `${at}[]`));
    if (value && typeof value === 'object')
      return Object.fromEntries(
        Object.entries(value).map(([key, item]) => [key, strip(item, `${at}.${key}`)])
      );
    return value;
  };
  return sha(JSON.stringify(strip(json, '$')));
}

/** Records the lock from the running build. `restart` runs between the two recordings. */
export async function recordContract(
  cfg: StackConfig,
  commit: string,
  restart: () => Promise<unknown>
): Promise<Contract> {
  if (existsSync(lockFile(cfg)))
    throw new Error(
      `${lockFile(cfg)} exists. A lock is recorded once; a change that breaks it is wrong.`
    );
  const first = await askAll(cfg);
  await restart();
  const second = new Map((await askAll(cfg)).map((asked) => [asked.key, asked]));
  const contract: Contract = {
    commit,
    recordedAt: new Date().toISOString(),
    answers: {},
    unstable: {}
  };
  for (const { key, answer, json } of first) {
    const again = second.get(key)!;
    const [one, two] = [answer, again.answer].map((a) => withoutGeneratedTime(a).headers);
    if (answer.status !== again.answer.status || JSON.stringify(one) !== JSON.stringify(two))
      throw new Error(`${key} has a status or header that differs between two runs of one build.`);
    if (answer.body !== again.answer.body) {
      const fields = json === undefined ? ['$'] : differingFields(json, again.json);
      contract.unstable[key] = fields;
      answer.body = json === undefined ? '<unstable>' : maskedHash(json, fields);
      answer.bodyBytes = -1;
    }
    contract.answers[key] = answer;
  }
  mkdirSync(join(cfg.workDir, 'contract'), { recursive: true });
  writeFileSync(lockFile(cfg), JSON.stringify(contract, null, 1));
  return contract;
}

/**
 * Whether an answer that differed from the lock did so because time passed: the original build no
 * longer gives the locked answer either, and now gives the same as the build under test. An original
 * that still answers as locked proves the difference was the build's own, even if it was gone when
 * asked again.
 */
export const movedWithTheClock = (locked: string, original: string | undefined, again: string) =>
  original !== undefined && original !== locked && original === again;

/**
 * Compares what the running build answers with the lock. Some answers move with the clock (the
 * activity feed is a window that ends now), so where one differs from the lock and `original` (the
 * build the lock was recorded from) is up beside it, both are asked again back to back: only the
 * same answer from the original counts as drift, and every drifted answer is named.
 */
export async function checkContract(
  cfg: StackConfig,
  original: StackConfig | null = null
): Promise<{ checked: number; broken: string[]; drifted: string[] }> {
  const contract = JSON.parse(readFileSync(lockFile(cfg), 'utf8')) as Contract;
  const comparable = ({ key, answer, json }: Asked): string => {
    if (key.endsWith(MEASURED_LATER)) return JSON.stringify([answer.status, answer.headers]);
    const unstable = contract.unstable[key];
    const body = json === undefined ? '<unstable>' : maskedHash(json, unstable ?? []);
    return JSON.stringify(
      withoutGeneratedTime(unstable ? { ...answer, body, bodyBytes: -1 } : answer)
    );
  };
  const locked = (key: string): string | undefined => {
    const expected = contract.answers[key];
    if (!expected) return undefined;
    return key.endsWith(MEASURED_LATER)
      ? JSON.stringify([expected.status, expected.headers])
      : JSON.stringify(withoutGeneratedTime(expected));
  };
  const asked = await askAll(cfg);
  const differing = asked.filter((one) => comparable(one) !== locked(one.key));

  const broken: string[] = [];
  const drifted: string[] = [];
  if (differing.length) {
    const keys = new Set(differing.map((one) => one.key));
    const [again, originals] = await Promise.all(
      [cfg, original].map(async (api) =>
        api ? new Map((await askAll(api, keys)).map((one) => [one.key, comparable(one)])) : null
      )
    );
    for (const one of differing) {
      const expected = locked(one.key);
      if (expected && movedWithTheClock(expected, originals?.get(one.key), again!.get(one.key)!))
        drifted.push(one.key);
      else broken.push(`${one.key}\n    expected ${expected}\n    got      ${comparable(one)}`);
    }
  }
  if (asked.length !== Object.keys(contract.answers).length)
    broken.push(
      `asked ${asked.length} requests, the lock holds ${Object.keys(contract.answers).length}`
    );
  return { checked: asked.length, broken, drifted };
}

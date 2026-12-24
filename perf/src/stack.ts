// Starts and stops the local stack the suite measures: a throwaway Postgres, a seeded library,
// the API and the built frontend — the same shape as production, minus the reverse proxy.

import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, openSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:net';
import { join } from 'node:path';
import { REPO_ROOT, PERF_ROOT, type StackConfig, type Target } from './config.ts';
import { joinStack } from './lock.ts';
import { availableBytes, FOOTPRINT_MB, limitsFor, memoryShortfall } from './memory.ts';
import { scoped, stopScopes, unitName, type ScopeRequest } from './scope.ts';

interface StackState {
  apiPid: number;
  /** Null when the stack was started without the frontend. */
  webPid: number | null;
  /** A second build of the API beside the first, while two are compared. */
  rivalPid?: number;
  cookies: string[];
  /** Systemd scopes the API and the frontend run in, when started with scopes. */
  units?: string[];
}

const statePath = (cfg: StackConfig) => join(cfg.workDir, 'state.json');
const log = (message: string) => console.log(`[stack] ${message}`);

function run(
  command: string,
  args: string[],
  options: { cwd?: string; env?: Record<string, string>; quiet?: boolean } = {}
) {
  const result = spawnSync(command, args, {
    cwd: options.cwd,
    env: { ...process.env, ...options.env },
    encoding: 'utf8',
    maxBuffer: 64 * 1024 * 1024
  });
  if (result.status !== 0) {
    const output = `${result.stdout ?? ''}${result.stderr ?? ''}`
      .trim()
      .split('\n')
      .slice(-30)
      .join('\n');
    throw new Error(
      `${command} ${args.slice(0, 4).join(' ')} failed (${result.status ?? result.error?.message}):\n${output}`
    );
  }
  if (!options.quiet && result.stdout?.trim())
    console.log(result.stdout.trim().split('\n').slice(-3).join('\n'));
  return result.stdout ?? '';
}

const sleep = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

async function waitFor(what: string, probe: () => Promise<boolean> | boolean, timeoutMs = 120_000) {
  const started = Date.now();
  while (Date.now() - started < timeoutMs) {
    try {
      if (await probe()) return;
    } catch {
      // not up yet
    }
    await sleep(500);
  }
  throw new Error(`Timed out waiting for ${what}.`);
}

function alive(pid: number): boolean {
  try {
    process.kill(pid, 0);
    return true;
  } catch {
    return false;
  }
}

/** CPU seconds a process has used so far (user + system), from /proc. Linux only; null elsewhere. */
export function cpuSeconds(pid: number): number | null {
  try {
    const stat = readFileSync(`/proc/${pid}/stat`, 'utf8');
    const fields = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
    return (Number(fields[11]) + Number(fields[12])) / 100;
  } catch {
    return null;
  }
}

/** Resident memory of a process in bytes, from /proc. Linux only; null elsewhere. */
export function residentBytes(pid: number): number | null {
  try {
    const match = /VmRSS:\s+(\d+) kB/.exec(readFileSync(`/proc/${pid}/status`, 'utf8'));
    return match ? Number(match[1]) * 1024 : null;
  } catch {
    return null;
  }
}

/** The startup scan and the first sweeps run right after boot; measuring through them is noise. */
async function waitUntilIdle(pid: number, name: string) {
  let calm = 0;
  for (let i = 0; i < 90 && calm < 3; i++) {
    const before = cpuSeconds(pid);
    await sleep(1000);
    const after = cpuSeconds(pid);
    if (before == null || after == null) return;
    calm = after - before < 0.15 ? calm + 1 : 0;
  }
  if (calm < 3) log(`${name} is still busy after 90 s; measuring anyway.`);
}

function makeTemplates(dir: string) {
  mkdirSync(dir, { recursive: true });
  // Four tracks with different covers: pink noise under a tone, so the FLAC is a realistic size
  // (a pure tone compresses to nothing) and the embedded 1000px cover is a realistic JPEG.
  for (let i = 0; i < 4; i++) {
    const out = join(dir, `template-${i}.flac`);
    if (existsSync(out)) continue;
    // The cover first, then muxed in as a still: asking for one video frame in the same command
    // ends the audio after that frame.
    const cover = join(dir, `cover-${i}.jpg`);
    run(
      'ffmpeg',
      [
        '-v',
        'error',
        '-y',
        '-f',
        'lavfi',
        '-i',
        `mandelbrot=size=1000x1000:rate=1:start_scale=${1 + i}`,
        '-vf',
        `hue=h=${i * 80}`,
        '-frames:v',
        '1',
        '-q:v',
        '3',
        cover
      ],
      { quiet: true }
    );
    run(
      'ffmpeg',
      [
        '-v',
        'error',
        '-y',
        '-f',
        'lavfi',
        '-i',
        `sine=frequency=${220 * (i + 1)}:duration=150`,
        '-f',
        'lavfi',
        '-i',
        'anoisesrc=color=pink:duration=150:amplitude=0.25',
        '-i',
        cover,
        '-filter_complex',
        '[0:a][1:a]amix=inputs=2[a]',
        '-map',
        '[a]',
        '-map',
        '2:v',
        '-c:a',
        'flac',
        '-ar',
        '44100',
        '-ac',
        '2',
        '-sample_fmt',
        's16',
        '-c:v',
        'copy',
        '-disposition:v',
        'attached_pic',
        out
      ],
      { quiet: true }
    );
    rmSync(cover);
  }
}

/** The Docker memory limit for this size's Postgres (always on: it runs under the Docker daemon, outside any scope). */
function postgresMemoryArgs(cfg: StackConfig): string[] {
  const limits = limitsFor(FOOTPRINT_MB[cfg.size].postgres);
  return ['--memory', `${limits.maxMb}m`, '--memory-swap', `${limits.maxMb + limits.swapMaxMb}m`];
}

/** The container's state, and the host port it publishes 5432 on; null when there is no container. */
function inspectPostgres(cfg: StackConfig): { running: boolean; hostPort: number | null } | null {
  const result = spawnSync(
    'docker',
    ['inspect', '-f', '{{.State.Running}} {{json .HostConfig.PortBindings}}', cfg.pgContainer],
    { encoding: 'utf8' }
  );
  if (result.status !== 0) return null;
  const [state, bindings] = [
    result.stdout.slice(0, result.stdout.indexOf(' ')),
    result.stdout.slice(result.stdout.indexOf(' ') + 1)
  ];
  let hostPort: number | null = null;
  try {
    hostPort =
      Number(
        (JSON.parse(bindings) as Record<string, { HostPort: string }[]>)['5432/tcp']?.[0]?.HostPort
      ) || null;
  } catch {
    /* no bindings */
  }
  return { running: state === 'true', hostPort };
}

function startPostgres(cfg: StackConfig) {
  let container = inspectPostgres(cfg);
  if (container && container.hostPort !== cfg.pgPort) {
    // Made with another PERF_PG_PORT: a container's ports are fixed, so make it again on the same volume.
    log(
      `re-creating ${cfg.pgContainer} on port ${cfg.pgPort} (it was on ${container.hostPort}; the data is kept)`
    );
    run('docker', ['rm', '-f', cfg.pgContainer], { quiet: true });
    container = null;
  }
  if (!container) {
    log(`starting Postgres (${cfg.pgContainer}) on 127.0.0.1:${cfg.pgPort}`);
    run(
      'docker',
      [
        'run',
        '-d',
        '--name',
        cfg.pgContainer,
        ...postgresMemoryArgs(cfg),
        '-e',
        'POSTGRES_PASSWORD=perf',
        '-e',
        'POSTGRES_DB=musichoarderdb',
        '-p',
        `127.0.0.1:${cfg.pgPort}:5432`,
        '-v',
        `${cfg.pgVolume}:/var/lib/postgresql/data`,
        'postgres:17.6',
        '-c',
        'shared_preload_libraries=pg_stat_statements',
        '-c',
        'pg_stat_statements.track=top',
        '-c',
        'pg_stat_statements.max=5000'
      ],
      { quiet: true }
    );
  } else {
    // A container from before the limit existed, or from another size's numbers.
    const update = spawnSync('docker', ['update', ...postgresMemoryArgs(cfg), cfg.pgContainer], {
      encoding: 'utf8'
    });
    if (update.status !== 0)
      log(`could not set the Postgres memory limit (${update.stderr.trim()}); going on without it`);
    if (!container.running) run('docker', ['start', cfg.pgContainer], { quiet: true });
  }
}

const portFree = (port: number) =>
  new Promise<boolean>((resolve) => {
    const server = createServer();
    server.once('error', () => resolve(false));
    server.listen(port, '127.0.0.1', () => server.close(() => resolve(true)));
  });

/** Fails early, naming the port, when something that is not this stack holds one of its ports. */
async function checkPorts(cfg: StackConfig) {
  const ours = inspectPostgres(cfg);
  const ports: [number, string, string][] = [
    [cfg.apiPort, 'API', 'PERF_API_PORT'],
    [cfg.webPort, 'frontend', 'PERF_WEB_PORT']
  ];
  // Our own Postgres, running on its port, holds it legitimately.
  if (!(ours?.running && ours.hostPort === cfg.pgPort))
    ports.push([cfg.pgPort, 'Postgres', 'PERF_PG_PORT']);
  for (const [port, what, variable] of ports) {
    if (await portFree(port)) continue;
    const container = spawnSync(
      'docker',
      ['ps', '--filter', `publish=${port}`, '--format', '{{.Names}}'],
      { encoding: 'utf8' }
    ).stdout?.trim();
    throw new Error(
      `Port ${port} (the ${what}) is already in use${container ? ` by the container ${container}` : ''}. ` +
        `Stop whatever holds it, or pick another port with ${variable}=<port> (set it for every perf command of this stack).`
    );
  }
}

/** Runs SQL in the perf database and returns psql's unaligned, tab-separated rows. */
export function psql(cfg: StackConfig, sql: string): string[][] {
  const out = run(
    'docker',
    [
      'exec',
      '-i',
      cfg.pgContainer,
      'psql',
      '-U',
      'postgres',
      '-d',
      'musichoarderdb',
      '-At',
      '-F',
      '\t',
      '-c',
      sql
    ],
    { quiet: true }
  );
  return out
    .split('\n')
    .filter(Boolean)
    .map((line) => line.split('\t'));
}

function spawnDetached(
  command: string,
  args: string[],
  cwd: string,
  env: Record<string, string>,
  logFile: string,
  scope: ScopeRequest | null
): number {
  const fd = openSync(logFile, 'w');
  // In a scope, systemd-run execs the command in place, so the pid below is still the command's.
  const [file, argv] = scope ? scoped(command, args, scope) : [command, args];
  const child = spawn(file, argv, {
    cwd,
    env: { ...process.env, ...env },
    detached: true,
    stdio: ['ignore', fd, fd]
  });
  child.unref();
  if (!child.pid) throw new Error(`Could not start ${command}.`);
  return child.pid;
}

/** Each API has its own thumbnails, so two builds side by side never serve each other's. */
const coversDir = (cfg: StackConfig) => join(cfg.workDir, `covers${cfg.rival ? '-rival' : ''}`);
export const apiLogFile = (cfg: StackConfig) =>
  join(cfg.workDir, `logs/api${cfg.rival ? '-rival' : ''}.log`);

function apiEnvironment(cfg: StackConfig): Record<string, string> {
  return {
    ASPNETCORE_ENVIRONMENT: 'Production',
    ASPNETCORE_URLS: cfg.apiUrl,
    ConnectionStrings__musichoarderdb: cfg.connection,
    MusicEnricher__SourceDirectory: join(cfg.workDir, 'source'),
    MusicEnricher__DestinationDirectory: join(cfg.workDir, 'destination'),
    Auth__OwnerEmail: cfg.ownerEmail,
    Auth__DataProtectionKeysPath: join(cfg.workDir, 'dpkeys'),
    Artwork__CoverCacheDir: coversDir(cfg),
    Frontend__PublicBaseUrl: cfg.webUrl,
    // Nothing here may call out: the rows are invented, and a provider lookup for them would be
    // both pointless traffic and noise in the numbers.
    http_proxy: 'http://127.0.0.1:9',
    https_proxy: 'http://127.0.0.1:9',
    no_proxy: 'localhost,127.0.0.1,::1',
    MusicEnricher__AutoScanIntervalMinutes: '0',
    MusicEnricher__EnableUpdateCheck: 'false',
    MusicEnricher__EnableAcoustIdProvider: 'false',
    MusicEnricher__EnableMusicBrainzWebProvider: 'false',
    MusicEnricher__EnableSpotifyApiProvider: 'false',
    MusicEnricher__EnableTrackerProvider: 'false',
    MusicEnricher__EnableDeezerProvider: 'false',
    MusicEnricher__EnableAppleMusicProvider: 'false',
    MusicEnricher__EnableYeTrackerProvider: 'false',
    MusicEnricher__EnableCanonicalAlbumFetch: 'false',
    MusicEnricher__EnableExternalCoverArtFetch: 'false',
    // Artist portraits are pre-seeded in ArtistImages pointing at the local frontend so we can
    // benchmark portrait loading offline; refresh/retry days are 0 so seeded rows never expire.
    MusicEnricher__EnableArtistImages: 'true',
    MusicEnricher__ArtistImageRefreshDays: '0',
    MusicEnricher__ArtistImageNotFoundRetryDays: '0',
    MusicEnricher__EnableLyricsBackfillSweep: 'false',
    MusicEnricher__EnableLyricsRecheckSweep: 'false',
    MusicEnricher__EnableAlbumSplitSelfHeal: 'false',
    MusicEnricher__EnableArtistCreditSelfHeal: 'false',
    MusicEnricher__EnableArtistCreditRepairSelfHeal: 'false',
    MusicEnricher__EnablePlaylistExport: 'false',
    MusicEnricher__EnableAutomaticQualityUpgrades: 'false',
    OTEL_EXPORTER_OTLP_ENDPOINT: '',
    Logging__LogLevel__Default: 'Information'
  };
}

export async function signIn(
  cfg: StackConfig,
  apiLog: string,
  email = cfg.ownerEmail
): Promise<{ cookies: string[] }> {
  // The console sender logs the link when no mail provider is configured; that log is the inbox.
  const requestToken = async (): Promise<string> => {
    const seen = (readFileSync(apiLog, 'utf8').match(/\[MAGIC LINK\]/g) ?? []).length;
    const response = await fetch(`${cfg.apiUrl}/api/auth/request-link`, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ email })
    });
    if (!response.ok)
      throw new Error(`request-link answered ${response.status}: ${await response.text()}`);
    let token: string | null = null;
    await waitFor(
      'the magic link in the API log',
      () => {
        const links = [
          ...readFileSync(apiLog, 'utf8').matchAll(
            /\[MAGIC LINK\][^\n]*[?&]token=([A-Za-z0-9_\-.%]+)/g
          )
        ];
        if (links.length <= seen) return false;
        token = decodeURIComponent(links[links.length - 1]![1]!);
        return true;
      },
      15_000
    );
    return token!;
  };

  const consume = await fetch(`${cfg.apiUrl}/api/auth/consume`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ token: await requestToken() })
  });
  if (!consume.ok) throw new Error(`auth/consume answered ${consume.status}`);
  const cookies = consume.headers
    .getSetCookie()
    .map((cookie) => cookie.split(';')[0]!)
    .filter((c) => !c.endsWith('='));
  if (cookies.length === 0) throw new Error('auth/consume set no cookie.');
  return { cookies };
}

export interface UpOptions {
  build: boolean;
  /** Start even when the machine looks short of memory. */
  force: boolean;
  /** Run the API and the frontend in systemd scopes (`useScopes`). */
  scopes: boolean;
  /** Start the frontend too. The load test and the contract lock only talk to the API. */
  web?: boolean;
  /** Called once the API and the frontend have pids, so the stack lock can follow them. */
  onStarted?: (pids: number[]) => void;
}

export async function up(cfg: StackConfig, options: UpOptions): Promise<Target> {
  await down(cfg, { quiet: true, keepDatabase: true });
  await checkPorts(cfg);
  const shortfall = memoryShortfall(cfg.size, availableBytes(), { build: options.build });
  if (shortfall && !options.force) throw new Error(shortfall);
  if (shortfall) log(`${shortfall.split('. ')[0]}; starting anyway (--force).`);
  for (const dir of ['templates', 'source', 'destination', 'dpkeys', 'covers', 'logs'])
    mkdirSync(join(cfg.workDir, dir), { recursive: true });

  log('generating template tracks');
  makeTemplates(join(cfg.workDir, 'templates'));

  startPostgres(cfg);
  await waitFor(
    'Postgres',
    () =>
      spawnSync('docker', [
        'exec',
        cfg.pgContainer,
        'psql',
        '-U',
        'postgres',
        '-d',
        'musichoarderdb',
        '-c',
        'select 1'
      ]).status === 0
  );

  const seedProject = join(PERF_ROOT, 'seed');
  const seedDll = join(seedProject, 'bin/Release/net11.0/MusicHoarder.PerfSeed.dll');
  // Published, not built: the image ships compiled code, and a build output would make every first
  // request look slower than it is in production.
  const apiDir = publishedApi;
  if (options.build || !existsSync(seedDll) || !existsSync(join(apiDir, 'MusicHoarder.Api.dll'))) {
    log('building the API and the seeder (Release)');
    run('dotnet', ['build', seedProject, '-c', 'Release', '--nologo', '-v', 'quiet'], {
      quiet: true
    });
    const api = join(REPO_ROOT, 'MusicHoarder.Api');
    const output = ['--ucr', '--self-contained', 'false', '-o', apiDir];
    run('dotnet', ['publish', api, '-c', 'Release', ...output, '--nologo', '-v', 'quiet'], {
      quiet: true
    });
  }

  log(`seeding ${cfg.songs} songs (skipped when already there)`);
  run('dotnet', [
    seedDll,
    // Migrations can spend as long committing WAL as executing SQL on a busy disk.
    '--connection',
    `${cfg.connection};Command Timeout=600`,
    '--songs',
    String(cfg.songs),
    '--source',
    join(cfg.workDir, 'source'),
    '--destination',
    join(cfg.workDir, 'destination'),
    '--templates',
    join(cfg.workDir, 'templates'),
    '--web-url',
    cfg.webUrl
  ]);
  psql(cfg, 'CREATE EXTENSION IF NOT EXISTS pg_stat_statements');

  const withWeb = options.web !== false;
  const frontendDir = join(REPO_ROOT, 'frontend');
  if (withWeb && (options.build || !existsSync(join(frontendDir, 'build/index.js')))) {
    log('building the frontend');
    if (!existsSync(join(frontendDir, 'node_modules')))
      run('bun', ['install', '--frozen-lockfile'], { cwd: frontendDir, quiet: true });
    run('bun', ['run', 'build'], { cwd: frontendDir, quiet: true });
  }

  const apiLog = join(cfg.workDir, 'logs/api.log');
  log(`starting the API on ${cfg.apiUrl}`);
  const scope = (part: 'api' | 'frontend'): ScopeRequest | null =>
    options.scopes
      ? {
          name: unitName(['mh-perf', cfg.instance, cfg.size, part]),
          peakMb: FOOTPRINT_MB[cfg.size][part]
        }
      : null;
  const apiScope = scope('api');
  const webScope = withWeb ? scope('frontend') : null;
  const units = [apiScope, webScope].flatMap((s) => (s ? [s.name] : []));
  const startedApiPid = spawnDetached(
    'dotnet',
    [join(apiDir, 'MusicHoarder.Api.dll')],
    apiDir,
    apiEnvironment(cfg),
    apiLog,
    apiScope
  );
  if (withWeb) log(`starting the frontend on ${cfg.webUrl}`);
  const webPid = !withWeb
    ? null
    : spawnDetached(
        'bun',
        ['build/index.js'],
        frontendDir,
        {
          NODE_ENV: 'production',
          PORT: String(cfg.webPort),
          HOST: '127.0.0.1',
          ORIGIN: cfg.webUrl,
          MUSICHOARDER_API_URL: cfg.apiUrl,
          OTEL_EXPORTER_OTLP_ENDPOINT: ''
        },
        join(cfg.workDir, 'logs/web.log'),
        webScope
      );
  writeFileSync(
    statePath(cfg),
    JSON.stringify({ apiPid: startedApiPid, webPid, cookies: [], units } satisfies StackState)
  );
  options.onStarted?.([startedApiPid, webPid].filter((pid) => pid != null));
  if (units.length) log(`running in systemd scopes ${units.map((u) => `${u}.scope`).join(', ')}`);

  try {
    await waitFor('the API', async () => {
      if (!alive(startedApiPid)) throw new Error('exited');
      return (await fetch(`${cfg.apiUrl}/api/auth/me`)).status === 401;
    });
    if (withWeb)
      await waitFor(
        'the frontend',
        async () => (await fetch(`${cfg.webUrl}/api/health`)).ok,
        60_000
      );
  } catch (error) {
    const tail = readFileSync(apiLog, 'utf8').split('\n').slice(-25).join('\n');
    throw new Error(`${(error as Error).message}\n--- api.log ---\n${tail}`, { cause: error });
  }

  await waitUntilIdle(startedApiPid, 'the API');
  const session = await signIn(cfg, apiLog);
  writeFileSync(
    statePath(cfg),
    JSON.stringify({ apiPid: startedApiPid, webPid, units, ...session } satisfies StackState)
  );
  log('stack is up');
  return target(cfg);
}

/**
 * `PERF_PRIORITY=1` puts the stack ahead of everything else on the machine, for steadier numbers on
 * one shared with other work. Never on a host that serves people: they are what it takes the CPU from.
 */
const PRIORITY = process.env.PERF_PRIORITY === '1';

/**
 * Swaps the running API for the build in `apiDir`, with the thumbnail cache emptied, so every
 * measured run starts from the same place. The sessions live in the database and stay valid.
 */
export async function restartApi(cfg: StackConfig, apiDir: string) {
  const state = JSON.parse(readFileSync(statePath(cfg), 'utf8')) as StackState;
  if (PRIORITY) spawnSync('docker', ['update', ...CONTAINER_PRIORITY, cfg.pgContainer]);
  const old = cfg.rival ? state.rivalPid : state.apiPid;
  // The API holds the machine's lock; this process does while there is none.
  joinStack(cfg.lockFile, cfg.workDir, process.pid);
  if (old && alive(old)) await stopApi(old);
  // A run that was killed leaves its API behind, and that one would answer in this one's place.
  if (await fetch(`${cfg.apiUrl}/api/auth/me`).catch(() => null))
    throw new Error(`Something else already answers on ${cfg.apiUrl}; stop it first.`);
  rmSync(coversDir(cfg), { recursive: true, force: true });
  mkdirSync(coversDir(cfg));
  const [command, ...args] = [...priority(), 'dotnet', join(apiDir, 'MusicHoarder.Api.dll')];
  const pid = spawnDetached(
    command!,
    args,
    apiDir,
    { ...apiEnvironment(cfg), ...slowOpens(cfg) },
    apiLogFile(cfg),
    null
  );
  joinStack(cfg.lockFile, cfg.workDir, pid);
  writeFileSync(
    statePath(cfg),
    JSON.stringify({ ...state, [cfg.rival ? 'rivalPid' : 'apiPid']: pid } satisfies StackState)
  );
  await waitFor('the API', async () => {
    if (!alive(pid)) throw new Error('exited');
    return (await fetch(`${cfg.apiUrl}/api/auth/me`)).status === 401;
  });
  await waitUntilIdle(pid, 'the API');
  return pid;
}

/**
 * On a machine other work shares, the measured API goes ahead of it: a p99 then says how long the
 * API took and not how long it queued behind somebody's compiler. systemd-run execs in place.
 */
const priority = () =>
  PRIORITY &&
  Bun.which('systemd-run') &&
  existsSync(`${process.env.XDG_RUNTIME_DIR}/systemd/private`)
    ? ['systemd-run', '--user', '--scope', '--quiet', '-p', 'CPUWeight=10000', '--']
    : [];

/** The same for a container, among the containers. */
export const CONTAINER_PRIORITY = PRIORITY ? ['--cpu-shares', '262144'] : [];

/** With `slowOpenMs`, the API opens music files as slowly as over a network mount. */
function slowOpens(cfg: StackConfig): Record<string, string> {
  if (!cfg.slowOpenMs) return {};
  const library = join(cfg.workDir, 'slow-open.so');
  run('gcc', ['-shared', '-fPIC', '-O2', '-o', library, join(import.meta.dir, 'load/slow-open.c')]);
  return {
    LD_PRELOAD: library,
    SLOW_OPEN_UNDER: ['source', 'destination'].map((dir) => join(cfg.workDir, dir, '/')).join(':'),
    SLOW_OPEN_MS: String(cfg.slowOpenMs)
  };
}

async function stopApi(pid: number) {
  process.kill(-pid, 'SIGTERM');
  await waitFor('the API to stop', () => !alive(pid), 30_000).catch(() =>
    process.kill(-pid, 'SIGKILL')
  );
}

/** The same stack seen from a second API beside the first: another build on the next port. */
export const rivalOf = (cfg: StackConfig): StackConfig => ({
  ...cfg,
  rival: true,
  apiPort: cfg.apiPort + 20,
  apiUrl: `http://127.0.0.1:${cfg.apiPort + 20}`
});

export async function stopRival(cfg: StackConfig) {
  const state = JSON.parse(readFileSync(statePath(cfg), 'utf8')) as StackState;
  if (state.rivalPid && alive(state.rivalPid)) await stopApi(state.rivalPid);
  writeFileSync(statePath(cfg), JSON.stringify({ ...state, rivalPid: undefined }));
}

export const publishedApi = join(REPO_ROOT, 'MusicHoarder.Api/bin/perf-publish');

/** The running local stack as a measurement target; throws when it is not up. */
export function target(cfg: StackConfig): Target {
  if (!existsSync(statePath(cfg)))
    throw new Error(
      `No ${cfg.size} stack is running. Start one with: bun perf up --size ${cfg.size}`
    );
  const state = JSON.parse(readFileSync(statePath(cfg), 'utf8')) as StackState;
  if (!alive(state.apiPid) || (state.webPid && !alive(state.webPid)) || !state.cookies?.length)
    throw new Error(
      `The ${cfg.size} stack is not running any more. Start it again with: bun perf up --size ${cfg.size}`
    );
  return {
    apiBase: cfg.apiUrl,
    webBase: cfg.webUrl,
    proxyBase: `${cfg.webUrl}/api/mh`,
    // The session cookie, as a browser (or the app shell's web view) sends it.
    headers: { cookie: state.cookies.join('; ') },
    cookies: state.cookies,
    local: cfg,
    label: `local stack, ${cfg.songs.toLocaleString('en')} songs`
  };
}

export function apiPid(cfg: StackConfig): number | null {
  if (!existsSync(statePath(cfg))) return null;
  return (JSON.parse(readFileSync(statePath(cfg), 'utf8')) as StackState).apiPid;
}

export async function down(
  cfg: StackConfig,
  options: { quiet?: boolean; keepDatabase?: boolean; purge?: boolean } = {}
) {
  if (existsSync(statePath(cfg))) {
    const state = JSON.parse(readFileSync(statePath(cfg), 'utf8')) as StackState;
    const pids = [state.apiPid, state.webPid, state.rivalPid].filter((pid) => pid != null);
    for (const pid of pids) {
      if (!alive(pid)) continue;
      // Negative pid: the whole process group, since each was started detached as its own leader.
      try {
        process.kill(-pid, 'SIGTERM');
      } catch {
        /* already gone */
      }
    }
    await sleep(800);
    for (const pid of pids) {
      if (alive(pid))
        try {
          process.kill(-pid, 'SIGKILL');
        } catch {
          /* already gone */
        }
    }
    // Anything else still in the stack's scopes (a child that left its process group).
    stopScopes(state.units ?? []);
    rmSync(statePath(cfg));
    if (!options.quiet) log('stopped the API and the frontend');
  }
  if (options.keepDatabase) return;
  spawnSync('docker', ['stop', cfg.pgContainer]);
  if (options.purge) {
    spawnSync('docker', ['rm', '-f', cfg.pgContainer]);
    spawnSync('docker', ['volume', 'rm', cfg.pgVolume]);
    rmSync(cfg.workDir, { recursive: true, force: true });
    if (!options.quiet) log('removed the database and the generated library');
  } else if (!options.quiet) {
    log(`stopped Postgres (the seeded database is kept; "down --purge" removes it)`);
  }
}

// The load test: k6 at a fixed arrival rate against a freshly restarted production build, each hot
// endpoint alone and then all of them together. Scored by p99 and p95, never by an average.

import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { availableParallelism } from 'node:os';
import { join } from 'node:path';
import type { StackConfig } from '../config.ts';
import { CONTAINER_PRIORITY, apiPid } from '../stack.ts';
import { formatMs } from '../stats.ts';
import { NoiseMeter, noisyCores, postgresParents, waitForQuiet } from './quiet.ts';
import { hotRoutes, type Route } from './routes.ts';
import { sessions } from './session.ts';

const K6_IMAGE = 'grafana/k6:2.4.0';
/** Times a pass is taken before a busy machine is accepted and the rows marked. */
const MAX_ATTEMPTS = 4;
/** All routes at this share of their own rate make the shared pass. */
const SHARED_RATE = 0.2;

export interface RouteResult {
  route: string;
  phase: 'alone' | 'together';
  requests: number;
  p50: number;
  p95: number;
  p99: number;
  max: number;
  /** Answers with another status than the route's. */
  errors: number;
  /** Requests k6 could not send on time: the machine, not the API, was the limit. */
  dropped: number;
  /** Cores that work outside the test used meanwhile. */
  foreignCores: number;
  noisy: boolean;
}

export interface LoadRun {
  label: string;
  commit: string;
  startedAt: string;
  results: RouteResult[];
  overall: { p50: number; p95: number; p99: number; requests: number } | null;
}

type Metric = { values: Record<string, number> };

export interface LoadOptions {
  label: string;
  commit: string;
  only: string[] | null;
  togetherSeconds: number;
  /** How long to wait for other work on the machine to finish first. */
  quietWaitMs: number;
  /** Called once everything is prepared and k6 is about to send. */
  onTraffic?: () => void;
}

export async function runLoad(cfg: StackConfig, options: LoadOptions): Promise<LoadRun> {
  const all = hotRoutes(cfg);
  const caller = (await sessions(cfg)).owner;
  const alone = options.only
    ? all.filter((route) => options.only!.some((name) => route.name === name))
    : all;
  if (alone.length === 0 && options.only?.length)
    throw new Error(`No route named ${options.only?.join(', ')}.`);

  const routes = await prepared(cfg, all, caller);
  const asked = new Set(alone.map((route) => route.name));
  await prime(
    cfg,
    routes.filter((route) => route.prime && (options.togetherSeconds > 0 || asked.has(route.name)))
  );

  const together: Scenario[] =
    options.togetherSeconds > 0
      ? routes.map((route) => ({
          id: `together_${route.name}`,
          route: route.name,
          rate: Math.max(1, Math.round(route.rate * SHARED_RATE)),
          seconds: options.togetherSeconds,
          vus: 10
        }))
      : [];
  // One pass per route, then one with everything in it.
  const passes: Scenario[][] = alone.map((route) => [
    {
      id: `alone_${route.name}`,
      route: route.name,
      rate: route.rate,
      seconds: route.seconds,
      vus: Math.max(10, route.rate)
    }
  ]);
  if (together.length) passes.push(together);

  const pid = apiPid(cfg)!;
  const meter = new NoiseMeter([pid], postgresParents(cfg.pgContainer));
  meter.start();
  const startedAt = new Date().toISOString();
  const results: RouteResult[] = [];
  let overall: LoadRun['overall'] = null;
  try {
    for (const scenarios of passes) {
      for (let attempt = 1; ; attempt++) {
        await waitForQuiet(meter, options.quietWaitMs);
        const from = Date.now();
        options.onTraffic?.();
        const metrics = await runK6(cfg, routes, scenarios);
        const foreignCores = meter.foreignCores(from, Date.now());
        const noisy = !(foreignCores < noisyCores());
        // Other work got in the way: its tail would be in the numbers, so take them again.
        if (noisy && attempt < MAX_ATTEMPTS && options.quietWaitMs > 0) continue;
        for (const s of scenarios) results.push({ ...read(metrics, s), foreignCores, noisy });
        if (scenarios === together) overall = readOverall(metrics, results);
        break;
      }
    }
  } finally {
    meter.stop();
  }
  return { label: options.label, commit: options.commit, startedAt, results, overall };
}

/** The routes with the headers they are asked with: the session, and for a revalidation its tag. */
export async function prepared(
  cfg: StackConfig,
  all: Route[],
  caller: Record<string, string>
): Promise<Route[]> {
  const routes: Route[] = [];
  for (const route of all) {
    const headers: Record<string, string> = { ...caller, ...route.headers };
    if (route.revalidate) {
      const first = await fetch(cfg.apiUrl + route.paths[0], { headers });
      await first.arrayBuffer();
      headers['if-none-match'] = first.headers.get('etag') ?? '';
    }
    routes.push({ ...route, headers });
  }
  return routes;
}

export interface Scenario {
  id: string;
  route: string;
  rate: number;
  seconds: number;
  vus: number;
  /** Where in the route's pool to start. */
  offset?: number;
}

type Metrics = Record<string, Metric>;

export async function runK6(
  cfg: StackConfig,
  routes: Route[],
  scenarios: Scenario[]
): Promise<Metrics> {
  const dir = join(cfg.workDir, 'load');
  mkdirSync(dir, { recursive: true });
  const plan = join(dir, 'plan.json');
  const summary = join(dir, 'summary.json');
  rmSync(summary, { force: true });
  const used = routes.filter((route) => scenarios.some((s) => s.route === route.name));
  // The plan holds the session cookie, so it goes again whatever happens.
  writeFileSync(plan, JSON.stringify({ base: cfg.apiUrl, routes: used, scenarios }), {
    mode: 0o600
  });
  writeFileSync(join(dir, 'k6.js'), readFileSync(join(import.meta.dir, 'k6.js')));
  // k6 on cores of its own, so generating the load does not slow what it measures.
  const cores = availableParallelism();
  const pinned = cores >= 8 ? ['--cpuset-cpus', `${cores - 3}-${cores - 1}`] : [];
  const user = `${process.getuid!()}:${process.getgid!()}`;
  const container = ['--rm', '--network', 'host', '--user', user, ...pinned, '-v', `${dir}:/load`];
  const script = ['run', '--quiet', '--no-usage-report', '/load/k6.js'];
  try {
    const k6 = Bun.spawn(
      ['docker', 'run', ...CONTAINER_PRIORITY, ...container, K6_IMAGE, ...script],
      {
        stdio: ['ignore', 'inherit', 'inherit']
      }
    );
    const exitCode = await k6.exited;
    if (exitCode !== 0) throw new Error(`k6 failed (${exitCode}).`);
  } finally {
    rmSync(plan, { force: true });
  }
  return JSON.parse(readFileSync(summary, 'utf8')) as Metrics;
}

const value = (metrics: Metrics, metric: string, tag: string, stat: string) =>
  metrics[`${metric}{${tag}}`]?.values[stat] ?? 0;

export function read(metrics: Metrics, s: Scenario): Omit<RouteResult, 'foreignCores' | 'noisy'> {
  const tag = `scenario:${s.id}`;
  return {
    route: s.route,
    phase: s.id.startsWith('alone_') ? 'alone' : 'together',
    requests: value(metrics, 'http_reqs', tag, 'count'),
    p50: value(metrics, 'http_req_duration', tag, 'med'),
    p95: value(metrics, 'http_req_duration', tag, 'p(95)'),
    p99: value(metrics, 'http_req_duration', tag, 'p(99)'),
    max: value(metrics, 'http_req_duration', tag, 'max'),
    errors: value(metrics, 'wrong_status', tag, 'count'),
    dropped: value(metrics, 'dropped_iterations', tag, 'count')
  };
}

const readOverall = (metrics: Metrics, results: RouteResult[]) => ({
  p50: value(metrics, 'http_req_duration', 'phase:together', 'med'),
  p95: value(metrics, 'http_req_duration', 'phase:together', 'p(95)'),
  p99: value(metrics, 'http_req_duration', 'phase:together', 'p(99)'),
  requests: results.filter((r) => r.phase === 'together').reduce((n, r) => n + r.requests, 0)
});

export async function prime(cfg: StackConfig, routes: Route[]) {
  const queue = routes.flatMap((route) =>
    route.paths.map((path) => ({ path, headers: route.headers! }))
  );
  await Promise.all(
    Array.from({ length: 8 }, async () => {
      for (let next = queue.pop(); next; next = queue.pop())
        await (await fetch(cfg.apiUrl + next.path, { headers: next.headers })).arrayBuffer();
    })
  );
}

export function renderLoad(run: LoadRun): string {
  const rows = run.results.map(
    (r) =>
      `| ${r.route} | ${r.phase} | ${r.requests} | ${formatMs(r.p50)} | ${formatMs(r.p95)} | ${formatMs(r.p99)} | ${formatMs(r.max)} | ${r.errors} | ${r.dropped} | ${r.foreignCores.toFixed(1)}${r.noisy ? ' noisy' : ''} |`
  );
  const overall = run.overall
    ? `\nEverything together: ${run.overall.requests} requests, p50 ${formatMs(run.overall.p50)}, p95 ${formatMs(run.overall.p95)}, p99 ${formatMs(run.overall.p99)}.\n`
    : '';
  return [
    `# Load: ${run.label} (${run.commit})`,
    overall,
    '| Endpoint | Pass | Requests | p50 | p95 | p99 | Max | Wrong status | Dropped | Other work (cores) |',
    '|---|---|---|---|---|---|---|---|---|---|',
    ...rows
  ].join('\n');
}

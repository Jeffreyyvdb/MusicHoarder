// Two builds of the API against each other: both run beside the same database, and short blocks of
// load alternate between them, so whatever else the machine is doing falls on both. A build against
// itself gives the noise floor: how large a gap means nothing.

import type { StackConfig } from '../config.ts';
import { rivalOf } from '../stack.ts';
import { formatMs, median } from '../stats.ts';
import { NoiseMeter, noisyCores, postgresParents, waitForQuiet } from './quiet.ts';
import { hotRoutes, type Route } from './routes.ts';
import { prepared, prime, read, runK6, type RouteResult, type Scenario } from './run.ts';
import { sessions } from './session.ts';

type Sample = Omit<RouteResult, 'foreignCores' | 'noisy'>;

export interface Duel {
  route: string;
  before: Side;
  after: Side;
  /** Median over the rounds of after's p99 divided by before's, each round's two blocks compared. */
  p99Ratio: number;
  p95Ratio: number;
  /** The rounds' own p99 ratios, lowest and highest. */
  p99Range: [number, number];
  rounds: number;
  /** Too few quiet rounds: the figures include rounds other work disturbed. */
  noisy: boolean;
  foreignCores: number;
}

interface Round {
  /** The build before and the build after, one sample per route. */
  sides: Sample[][];
  foreignCores: number;
}

interface Side {
  p50: number;
  p95: number;
  p99: number;
  requests: number;
  errors: number;
  dropped: number;
}

export interface DuelOptions {
  only: string[] | null;
  rounds: number;
  seconds: number;
  /** Ask for every route at once instead of one after the other. */
  together: boolean;
  /** How long one endpoint may spend waiting for quiet and repeating disturbed rounds. */
  quietSeconds: number;
  /** Both APIs, so neither counts as other work. */
  pids: number[];
}

/** `cfg`'s API is the build before, its rival the build after; both are up. */
export async function runDuel(cfg: StackConfig, options: DuelOptions): Promise<Duel[]> {
  const caller = (await sessions(cfg)).owner;
  const chosen = hotRoutes(cfg).filter((r) => !options.only || options.only.includes(r.name));
  if (chosen.length === 0) throw new Error(`No route named ${options.only?.join(', ')}.`);
  const apis = [cfg, rivalOf(cfg)];
  const routes = await Promise.all(apis.map((api) => prepared(api, chosen, caller)));
  for (const [i, api] of apis.entries())
    await prime(
      api,
      routes[i]!.filter((r) => r.prime)
    );

  const meter = new NoiseMeter(options.pids, postgresParents(cfg.pgContainer));
  meter.start();
  const groups: Route[][] = options.together ? [chosen] : chosen.map((route) => [route]);
  const duels: Duel[] = [];
  for (const group of groups) {
    let kept: Round[] = [];
    let quietRounds = 0;
    const deadline = Date.now() + options.quietSeconds * 1000;
    for (let turn = 0; quietRounds < options.rounds; turn++) {
      const late = Date.now() > deadline;
      if (late && kept.length >= options.rounds) break;
      if (!late && options.quietSeconds > 0) await waitForQuiet(meter, deadline - Date.now());
      const scenarios = group.map((route): Scenario => {
        const rate = options.together ? Math.max(1, Math.round(route.rate / 5)) : route.rate;
        return {
          id: `${options.together ? 'together' : 'alone'}_${route.name}`,
          route: route.name,
          rate,
          seconds: options.seconds,
          vus: Math.max(10, rate),
          // Each round asks for paths no round before it asked for, as long as the pool lasts.
          offset: turn * rate * options.seconds
        };
      });
      const from = Date.now();
      const sides: Sample[][] = [[], []];
      // Who goes first alternates too.
      for (const at of turn % 2 ? [1, 0] : [0, 1]) {
        const metrics = await runK6(apis[at]!, routes[at]!, scenarios);
        sides[at] = scenarios.map((s) => read(metrics, s));
      }
      const foreignCores = meter.foreignCores(from, Date.now());
      kept.push({ sides, foreignCores });
      if (foreignCores < noisyCores()) quietRounds++;
    }
    // Disturbed rounds count only when there are too few quiet ones; the row then says so.
    const enough = quietRounds >= Math.min(3, options.rounds);
    if (enough) kept = kept.filter((round) => round.foreignCores < noisyCores());
    const samples = [0, 1].map((at) => kept.map((round) => round.sides[at]!));
    for (const [i, route] of group.entries()) {
      const [before, after] = samples.map((rounds) => rounds.map((round) => round[i]!));
      const ratios = before!.map((b, r) => after![r]!.p99 / b.p99);
      const duel: Duel = {
        route: route.name,
        before: side(before!),
        after: side(after!),
        p99Ratio: median(ratios),
        p95Ratio: median(before!.map((b, r) => after![r]!.p95 / b.p95)),
        p99Range: [Math.min(...ratios), Math.max(...ratios)],
        rounds: kept.length,
        noisy: !enough,
        foreignCores: median(kept.map((round) => round.foreignCores))
      };
      duels.push(duel);
      console.log(duelRow(duel));
    }
  }
  meter.stop();
  return duels;
}

const side = (samples: Sample[]): Side => ({
  p50: median(samples.map((s) => s.p50)),
  p95: median(samples.map((s) => s.p95)),
  p99: median(samples.map((s) => s.p99)),
  requests: samples.reduce((n, s) => n + s.requests, 0),
  errors: samples.reduce((n, s) => n + s.errors, 0),
  dropped: samples.reduce((n, s) => n + s.dropped, 0)
});

export const DUEL_HEAD = [
  '| Endpoint | p50 | p95 | p99 | p99 change (rounds) | p95 change | Requests | Wrong status | Dropped | Other work (cores) |',
  '|---|---|---|---|---|---|---|---|---|---|'
].join('\n');

const change = (ratio: number) => `${ratio >= 1 ? '+' : ''}${((ratio - 1) * 100).toFixed(0)}%`;

export function duelRow(d: Duel): string {
  const pair = (stat: 'p50' | 'p95' | 'p99') =>
    `${formatMs(d.before[stat])} → ${formatMs(d.after[stat])}`;
  return `| ${d.route} | ${pair('p50')} | ${pair('p95')} | ${pair('p99')} | ${change(d.p99Ratio)} (${change(d.p99Range[0])} to ${change(d.p99Range[1])}) | ${change(d.p95Ratio)} | ${d.before.requests} + ${d.after.requests} | ${d.before.errors} + ${d.after.errors} | ${d.before.dropped} + ${d.after.dropped} | ${d.foreignCores.toFixed(1)}${d.noisy ? ' (noisy)' : ''} |`;
}

/** Identical builds differ by less than this on a quiet machine; see the README. */
const NOISE_RATIO = 1.2;
/** Under a millisecond it is the clock and the scheduler, not the API. */
const NOISE_MS = 1;

/**
 * The endpoints whose tail got worse by more than the noise: the p99, or the p95, which a short run
 * measures far more steadily. One run flags; only an endpoint flagged by a second one has regressed.
 */
export const regressions = (duels: Duel[]): string[] =>
  duels
    .filter(
      (d) =>
        // One that answers fewer requests in the same time is slower, whatever those few took.
        d.after.requests < d.before.requests * 0.9 ||
        [
          { ratio: d.p99Ratio, ms: d.after.p99 - d.before.p99 },
          { ratio: d.p95Ratio, ms: d.after.p95 - d.before.p95 }
        ].some((tail) => tail.ratio > NOISE_RATIO && tail.ms > NOISE_MS)
    )
    .map((d) => d.route);

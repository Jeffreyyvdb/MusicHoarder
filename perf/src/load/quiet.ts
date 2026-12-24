// How busy the machine is with work that is not this load test. A p99 taken while another session
// compiles measures the compiler, so a run waits for quiet and marks the rows that did not get it.

import { readFileSync, readdirSync } from 'node:fs';
import { availableParallelism } from 'node:os';

const TICKS_PER_SECOND = 100;
const OURS = /MusicHoarder\.Api\.dll|^k6 |^postgres|k6\.js|cli\.ts/;

/** CPU seconds used so far by the whole machine and by the processes that are part of the test. */
function usage(apis: number[], postgres: Set<number>) {
  const [, user, nice, system, , , irq, softirq] = readFileSync('/proc/stat', 'utf8')
    .split('\n')[0]!
    .split(/\s+/)
    .map(Number);
  let ours = 0;
  for (const entry of readdirSync('/proc')) {
    const pid = Number(entry);
    if (!pid) continue;
    try {
      const stat = readFileSync(`/proc/${pid}/stat`, 'utf8');
      const command = readFileSync(`/proc/${pid}/cmdline`, 'utf8').replaceAll('\0', ' ');
      const fields = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      const mine =
        apis.includes(pid) ||
        pid === process.pid ||
        postgres.has(Number(fields[1])) ||
        /^k6 |\/k6 /.test(command);
      // ffmpeg and ffprobe, which the API starts for a stream.
      const helper = apis.includes(Number(fields[1]));
      if (helper || (mine && OURS.test(command))) ours += Number(fields[11]) + Number(fields[12]);
    } catch {
      // gone between the listing and the read
    }
  }
  const total = user! + nice! + system! + irq! + softirq!;
  return { total: total / TICKS_PER_SECOND, ours: ours / TICKS_PER_SECOND };
}

/** The Postgres of this stack: its backends are the children of the container's first process. */
export function postgresParents(container: string): Set<number> {
  const pid = Bun.spawnSync(['docker', 'inspect', '-f', '{{.State.Pid}}', container]);
  return new Set([Number(pid.stdout.toString())]);
}

export class NoiseMeter {
  private readonly samples: { at: number; foreign: number }[] = [];
  private timer: ReturnType<typeof setInterval> | null = null;

  constructor(
    private readonly apis: number[],
    private readonly postgres: Set<number>
  ) {}

  start() {
    let before = { at: Date.now(), ...usage(this.apis, this.postgres) };
    this.timer = setInterval(() => {
      const now = { at: Date.now(), ...usage(this.apis, this.postgres) };
      const seconds = (now.at - before.at) / 1000;
      const foreign = now.total - before.total - Math.max(0, now.ours - before.ours);
      this.samples.push({ at: now.at, foreign: Math.max(0, foreign) / seconds });
      before = now;
    }, 1000);
  }

  stop() {
    if (this.timer) clearInterval(this.timer);
  }

  /** Average cores other work used between two moments. */
  foreignCores(from: number, to: number): number {
    const within = this.samples.filter((s) => s.at > from && s.at <= to + 1000);
    return within.length ? within.reduce((sum, s) => sum + s.foreign, 0) / within.length : NaN;
  }

  latest(count: number): number[] {
    return this.samples.slice(-count).map((s) => s.foreign);
  }
}

/** Above this share of the cores used by other work, a row's tail is not to be trusted. */
export const noisyCores = () => availableParallelism() * 0.25;

export async function waitForQuiet(meter: NoiseMeter, limitMs: number): Promise<boolean> {
  const started = Date.now();
  let told = false;
  const enough = 3;
  while (Date.now() - started < limitMs) {
    await Bun.sleep(1000);
    const recent = meter.latest(enough);
    if (recent.length === enough && recent.every((cores) => cores < noisyCores())) return true;
    if (recent.length === enough && !told) {
      console.log('[load] the machine is busy with other work; waiting for it to calm down');
      told = true;
    }
  }
  return false;
}

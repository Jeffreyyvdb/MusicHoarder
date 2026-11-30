import { describe, expect, it } from 'vitest';
import {
  apply,
  enabled,
  initialWorld,
  quiescent,
  sessionDto,
  stateKey,
  USER_EVENTS,
  type Event,
  type Fixes,
  type World
} from './sync-model';

/**
 * Explicit-state BFS over every interleaving of the sync model (./sync-model.ts): two devices
 * (`SYNC_DEVICES=3` for three) and the server, from three starting worlds (nobody holds a
 * session; A holds it playing; A holds it paused), every event any device or the server can take
 * explored in every order, up to DEPTH events of which at most USER_BUDGET are a person's. CI runs
 * depth 4; deeper runs set `SYNC_DEPTH`.
 *
 * Invariants, checked in every reachable state:
 *  - only a claim a person asked for moves the session (a step-aside, a command carried out, a
 *    retry of a claim that already landed never does), so no two devices hand it back and forth;
 *  - a command counted as landed was carried out by its target (or by one sent after it), and no
 *    device carries one out twice;
 *  - no command already on its way to a device when a person presses Play there is carried out
 *    after that Play (a transfer excepted: it is itself a request to play there);
 *  - at rest (every stream open and drained, nothing queued, in flight, pending or adopting): at
 *    most one device plays, it is the one the server names, the last device a person pressed Play
 *    on is playing, and every device shows the server's session.
 */

const DEPTH = Number(import.meta.env.SYNC_DEPTH ?? 4);
const USER_BUDGET = Number(import.meta.env.SYNC_USER_EVENTS ?? 2);

const label = (e: Event) =>
  [
    e.kind,
    e.d,
    'to' in e ? e.to : '',
    'command' in e ? e.command : '',
    'outcome' in e ? e.outcome : ''
  ]
    .filter(Boolean)
    .join(' ');

function violations(w: World): string[] {
  const out = [...w.ghost.violations];
  for (const [d, ids] of Object.entries(w.ghost.executed))
    if (new Set(ids).size !== ids.length)
      out.push(`${d} carried out a command twice: ${ids.join(',')}`);
  if (quiescent(w)) {
    const playing = Object.entries(w.clients)
      .filter(([, c]) => c.loaded && c.playing)
      .map(([d]) => d);
    if (playing.length > 1) out.push(`at rest, ${playing.join(' and ')} both play the session`);
    if (playing.length === 1 && w.server.session?.active !== playing[0])
      out.push(`at rest, ${playing[0]} plays while the session names ${w.server.session?.active}`);
    const asked = w.ghost.lastPlay;
    if (asked && !w.clients[asked].playing)
      out.push(`at rest, ${asked} was the last device asked to play and is silent`);
    const dto = JSON.stringify(sessionDto(w));
    for (const [d, c] of Object.entries(w.clients))
      if (JSON.stringify(c.session) !== dto)
        out.push(`at rest, ${d} shows v${c.session?.version} of v${w.server.session?.version}`);
  }
  return out;
}

const kindOf = (v: string) =>
  v.replace(/\b[ABC]\b|c\d+|v\d+|\b(?:pause|resume|next)\b(?= sent)/g, '_');

function record(found: Map<string, string>, vs: string[], path: string[]): void {
  for (const v of vs) if (!found.has(kindOf(v))) found.set(kindOf(v), `${path.join(' → ')}: ${v}`);
}

/** Every violation class reachable within the bound, each with the first (shortest) trace found. */
function explore(start: World, depth: number, userBudget: number) {
  type Node = { w: World; path: string[]; users: number };
  const key = (n: Node) => `${n.users}|${stateKey(n.w)}`;
  const seen = new Set<string>();
  let frontier: Node[] = [{ w: start, path: [], users: 0 }];
  seen.add(key(frontier[0]));
  const found = new Map<string, string>();
  for (let level = 0; level < depth; level++) {
    const next: Node[] = [];
    for (const n of frontier) {
      for (const e of enabled(n.w)) {
        const users = n.users + (USER_EVENTS.has(e.kind) ? 1 : 0);
        if (users > userBudget) continue;
        const child: Node = { w: apply(n.w, e), path: [...n.path, label(e)], users };
        const k = key(child);
        if (seen.has(k)) continue;
        seen.add(k);
        const vs = violations(child.w);
        record(found, vs, child.path);
        if (vs.length === 0) next.push(child);
      }
    }
    frontier = next;
  }
  return { states: seen.size, found };
}

const DEVICES = ['A', 'B', 'C'].slice(0, Number(import.meta.env.SYNC_DEVICES ?? 2));

const STARTS: [string, (fixes?: Fixes) => World][] = [
  ['no session yet', (f) => initialWorld(DEVICES, null, false, f)],
  ['A holds it, playing', (f) => initialWorld(DEVICES, 'A', true, f)],
  ['A holds it, paused', (f) => initialWorld(DEVICES, 'A', false, f)]
];

const BOTH: Fixes = { ignoreOlderSnapshot: true, claimAnsweredOnce: true, dropStaleCommands: true };

function run(
  fixes: Fixes | undefined,
  depth = DEPTH
): { states: number; found: Map<string, string> } {
  const found = new Map<string, string>();
  let states = 0;
  for (const [name, start] of STARTS) {
    const r = explore(start(fixes), depth, USER_BUDGET);
    states += r.states;
    if (import.meta.env.SYNC_DEPTH)
      console.info(`${JSON.stringify(fixes ?? {})} ${name}: ${r.states} states`);
    for (const [k, trace] of r.found) if (!found.has(k)) found.set(k, trace);
  }
  return { states, found };
}

/**
 * The shortest traces of the four counterexamples, as the depth-7 searches printed them (the
 * fourth surfaced once the first three were fixed in the model; its sharper invariant then finds it
 * at depth 3 in the code as it is).
 */
const COUNTEREXAMPLES: [string, Event[]][] = [
  [
    'a claim from _ no user action asked for moved the session from _',
    [
      { kind: 'intent', d: 'A' },
      { kind: 'flush', d: 'A' },
      { kind: 'heartbeat', d: 'A' },
      { kind: 'respond', d: 'A' },
      { kind: 'intent', d: 'B' },
      { kind: 'flush', d: 'B' },
      { kind: 'flush', d: 'A' }
    ]
  ],
  [
    'at rest, _ was the last device asked to play and is silent',
    [
      { kind: 'intent', d: 'B' },
      { kind: 'blip', d: 'B' },
      { kind: 'flush', d: 'B' },
      { kind: 'deliver', d: 'A' },
      { kind: 'respond', d: 'B' },
      { kind: 'deliver', d: 'B' },
      { kind: 'deliver', d: 'B' }
    ]
  ],
  [
    '_ carried out a _ sent before a person last pressed Play there',
    [
      { kind: 'remote', d: 'B', command: 'pause' },
      { kind: 'intent', d: 'A' },
      { kind: 'deliver', d: 'A' }
    ]
  ],
  [
    'transfer _ to _ counted as landed, never carried out',
    [
      { kind: 'intent', d: 'B' },
      { kind: 'blip', d: 'B' },
      { kind: 'flush', d: 'B' },
      { kind: 'respond', d: 'B' },
      { kind: 'transfer', d: 'B', to: 'A' },
      { kind: 'deliver', d: 'B' }
    ]
  ]
];

function replay(events: Event[], fixes?: Fixes): string[] {
  let w = initialWorld(['A', 'B'], 'A', true, fixes);
  for (const e of events) {
    expect(enabled(w).map(label), `${label(e)} is enabled`).toContain(label(e));
    w = apply(w, e);
  }
  return violations(w).map(kindOf);
}

const KNOWN = COUNTEREXAMPLES.map(([kind]) => kind);

describe(`playback sync, every interleaving to depth ${DEPTH} with at most ${USER_BUDGET} user actions`, () => {
  it('finds no violation but the four known counterexamples, as the code is', () => {
    const { states, found } = run(undefined);
    expect(states).toBeGreaterThan(1000);
    const unknown = [...found].filter(([kind]) => !KNOWN.includes(kind)).map(([, trace]) => trace);
    expect(unknown, `unexpected violations in ${states} states`).toEqual([]);
    if (DEPTH >= 7)
      expect([...found.keys()].sort(), 'every known counterexample is reachable').toEqual(
        [...KNOWN].sort()
      );
  });

  it('keeps every invariant with the three suggested fixes', () => {
    const { states, found } = run(BOTH);
    expect([...found.values()], `violations in ${states} states`).toEqual([]);
  });

  for (const [kind, trace] of COUNTEREXAMPLES) {
    it.fails(`counterexample: ${kind}`, () => {
      expect(replay(trace)).toEqual([]);
    });

    it(`pins the counterexample, and that the suggested fixes close it: ${kind}`, () => {
      expect(replay(trace)).toContain(kind);
      expect(replay(trace, BOTH)).toEqual([]);
    });
  }
});

import type { PlaybackCommandName, PlaybackSession } from './wire';
import {
  deriveMode,
  isSuperseded,
  landedCommands,
  shouldApplySession,
  snapshotReportFor,
  withLocalClaim,
  type PendingCommand
} from './session';

/**
 * An explicit-state model of playback sync ("Connect") for the invariant checks: N devices running
 * the client store's side of the protocol and the server's coordinator, every timer, network
 * delivery and user action an atomic event. Every decision the client store takes through a pure
 * rule calls the real one from `./session`; the glue around them is transcribed from
 * `#lib/stores/playback-sync.svelte.ts` (cited `store:<line>`) and the server from
 * `MusicHoarder.Api/Playback/PlaybackCoordinator.cs` (cited `coord:<line>`).
 *
 * Abstractions: one song (the session's), so a device's player is "nothing / the session's track,
 * playing or not"; time is gone, so a timer is an event that may fire whenever it is armed, the
 * claim retry window never runs out (store:411-415), and the reconnect grace is either a silent
 * blip (inside it) or a full disconnect (past it). The 60-second retry window and the 20-second
 * heartbeat are therefore modelled as "eventually".
 */

export type Dev = string;

export interface ServerSession {
  version: number;
  /** Claims processed (only read by the dropStaleCommands fix). */
  claims: number;
  active: Dev | null;
  playing: boolean;
  lastCommandId: string | null;
}

export type StreamMessage =
  | { t: 'snapshot'; session: PlaybackSession | null }
  | { t: 'session'; session: PlaybackSession }
  | { t: 'command'; id: string; command: PlaybackCommandName; from: Dev; epoch: number };

export interface Queued {
  claim: boolean;
  inResponseTo: string | null;
  stopped: boolean;
}

export interface Client {
  /** The player: nothing, or the session's track; `playing` includes a pick still loading. */
  loaded: boolean;
  playing: boolean;
  session: PlaybackSession | null;
  lastVersion: number | null;
  claimPending: boolean;
  /** Bumped by every claim() (a fix's bookkeeping; constant 0 without it). */
  claimGen: number;
  /** The server's claim count when this device's last claim was answered (dropStaleCommands). */
  claimEpoch: number;
  /** A transfer's pick-up: the command id, while its play() has not answered. */
  adopting: string | null;
  queued: Queued | null;
  /** A report the server has processed whose answer has not arrived; `failed` never reached it. */
  inFlight: {
    claim: boolean;
    gen: number;
    epoch: number;
    accepted: boolean;
    session: PlaybackSession | null;
  } | null;
  pending: { command: PendingCommand; seq: number }[];
  reachedSeq: Record<string, number>;
  transferringTo: Dev | null;
  inbox: StreamMessage[];
  connected: boolean;
}

/**
 * The two fixes the report suggests, as switches, so the check can show what each closes. Off is
 * the code as it is.
 */
export interface Fixes {
  /** A snapshot older than the session already applied is ignored (store:357-372). */
  ignoreOlderSnapshot: boolean;
  /** A claim's success clears the claim it answered, retries riding on it included (store:540). */
  claimAnsweredOnce: boolean;
  /**
   * A command carries the server's claim count when it was sent; a device skips (and only
   * acknowledges) any but a transfer while its own claim is pending or when it was sent before the
   * claim this device last had answered.
   */
  dropStaleCommands: boolean;
}

export const NO_FIXES: Fixes = {
  ignoreOlderSnapshot: false,
  claimAnsweredOnce: false,
  dropStaleCommands: false
};

export interface World {
  fixes: Fixes;
  server: {
    session: ServerSession | null;
    /** A stream open (or inside the reconnect grace). */
    connected: Record<Dev, boolean>;
    /** A state report since the current connection began (coord:588-589). */
    reported: Record<Dev, boolean>;
    held: Record<Dev, StreamMessage[]>;
    nextCommand: number;
  };
  clients: Record<Dev, Client>;
  commandSeq: number;
  /** Checker bookkeeping, not protocol state. */
  ghost: {
    /** A user action asked for the session on this device and no claim of its has landed since. */
    owed: Record<Dev, boolean>;
    /** Commands each device carried out, by id, in order. */
    executed: Record<Dev, string[]>;
    /** Per device, the commands already on their way to it when a person last pressed Play there. */
    staleFor: Record<Dev, string[]>;
    /** Times the server's active device changed. */
    moves: number;
    /** The device the most recent user action asked to play here (intent or Play here), if that was the latest action. */
    lastPlay: Dev | null;
    violations: string[];
  };
}

export type Event =
  | { kind: 'intent'; d: Dev }
  | { kind: 'localPause'; d: Dev }
  | { kind: 'playHere'; d: Dev }
  | { kind: 'remote'; d: Dev; command: 'pause' | 'resume' | 'next' }
  | { kind: 'transfer'; d: Dev; to: Dev }
  | { kind: 'flush'; d: Dev }
  | { kind: 'flushOffline'; d: Dev }
  | { kind: 'respond'; d: Dev }
  | { kind: 'heartbeat'; d: Dev }
  | { kind: 'deliver'; d: Dev }
  | { kind: 'adopted'; d: Dev; outcome: 'played' | 'blocked' }
  | { kind: 'timeout'; d: Dev }
  | { kind: 'blip'; d: Dev }
  | { kind: 'disconnect'; d: Dev }
  | { kind: 'reconnect'; d: Dev };

/** Events a person causes; every other event is the protocol acting on its own. */
export const USER_EVENTS = new Set<Event['kind']>([
  'intent',
  'localPause',
  'playHere',
  'remote',
  'transfer'
]);

// eslint-disable-next-line unicorn/prefer-structured-clone -- the state is plain JSON and this is the search's hot path, where JSON round-trips beat structuredClone
const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v)) as T;

export function initialWorld(
  devices: Dev[],
  holder: Dev | null,
  playing: boolean,
  fixes: Fixes = NO_FIXES
): World {
  const session: ServerSession | null = holder
    ? { version: 1, claims: 0, active: holder, playing, lastCommandId: null }
    : null;
  const world: World = {
    fixes,
    server: {
      session,
      connected: Object.fromEntries(devices.map((d) => [d, true])),
      reported: Object.fromEntries(devices.map((d) => [d, true])),
      held: Object.fromEntries(devices.map((d) => [d, []])),
      nextCommand: 0
    },
    clients: {},
    commandSeq: 0,
    ghost: {
      owed: Object.fromEntries(devices.map((d) => [d, false])),
      executed: Object.fromEntries(devices.map((d) => [d, []])),
      staleFor: Object.fromEntries(devices.map((d) => [d, []])),
      moves: 0,
      lastPlay: null,
      violations: []
    }
  };
  for (const d of devices) {
    const dto = sessionDto(world);
    world.clients[d] = {
      loaded: holder === d,
      playing: holder === d && playing,
      session: dto,
      lastVersion: dto?.version ?? null,
      claimPending: false,
      claimGen: 0,
      claimEpoch: 0,
      adopting: null,
      queued: null,
      inFlight: null,
      pending: [],
      reachedSeq: {},
      transferringTo: null,
      inbox: [],
      connected: true
    };
  }
  return world;
}

// ── server ───────────────────────────────────────────────────────────────────

/** coord:548-551 with Reachability (coord:580-602) at "within the window". */
function isLive(w: World): boolean {
  const active = w.server.session?.active;
  return !!active && w.server.connected[active] && w.server.reported[active];
}

/** coord:497-521: the DTO every stream and answer carries. */
export function sessionDto(w: World): PlaybackSession | null {
  const s = w.server.session;
  if (!s) return null;
  return {
    version: s.version,
    songId: 1,
    title: null,
    artist: null,
    album: null,
    queue: [1],
    queueIndex: 0,
    positionMs: 0,
    durationMs: null,
    isPlaying: s.playing && isLive(w),
    playbackRate: 1,
    radioSeedId: null,
    shuffle: false,
    activeDeviceId: s.active,
    activeDeviceName: s.active,
    live: isLive(w),
    lastCommandId: s.lastCommandId,
    updatedAtUtc: null
  };
}

function broadcast(w: World, message: StreamMessage): void {
  for (const [d, c] of Object.entries(w.clients))
    if (w.server.connected[d] && c.connected) c.inbox.push(clone(message));
}

/**
 * coord:453-486. `changed` is an accepted report. A playing session whose device is unreachable is
 * frozen paused (coord:459-467); a live or playing flip with no report still bumps the version.
 */
function evaluate(w: World, changed: boolean, before: { live: boolean; playing: boolean }): void {
  const s = w.server.session;
  if (!s) return;
  if (s.playing && !isLive(w)) s.playing = false;
  const live = isLive(w);
  if (changed || live !== before.live || s.playing !== before.playing) {
    s.version++;
    broadcast(w, { t: 'session', session: sessionDto(w)! });
  }
}

function emitted(w: World): { live: boolean; playing: boolean } {
  return { live: isLive(w), playing: (w.server.session?.playing ?? false) && isLive(w) };
}

/** coord:172-239, ReportAsync. Returns the answer. */
function serverReport(
  w: World,
  d: Dev,
  report: { claim: boolean; inResponseTo: string | null; isPlaying: boolean }
): { accepted: boolean; session: PlaybackSession | null } {
  const before = emitted(w);
  const isActive = w.server.session?.active === d;
  const accepted = report.claim || isActive;
  w.server.reported[d] = true;
  if (accepted) {
    if (w.server.session?.active !== d) {
      w.ghost.moves++;
      if (!w.ghost.owed[d])
        w.ghost.violations.push(
          `a claim from ${d} no user action asked for moved the session from ${w.server.session?.active ?? 'nobody'}`
        );
    }
    if (report.claim) w.ghost.owed[d] = false;
    const s = (w.server.session ??= {
      version: 0,
      claims: 0,
      active: null,
      playing: false,
      lastCommandId: null
    });
    if (report.claim && w.fixes.dropStaleCommands) s.claims++;
    s.active = d;
    s.playing = report.isPlaying;
    if (report.inResponseTo) s.lastCommandId = report.inResponseTo;
  }
  evaluate(w, accepted, before);
  return { accepted, session: sessionDto(w) };
}

/** coord:243-312, SendCommandAsync. Returns the command id, or the error code. */
function serverCommand(
  w: World,
  from: Dev,
  command: PlaybackCommandName,
  target: Dev
): { id: string } | { error: string } {
  const s = w.server.session;
  if (!s) return { error: 'no_session' };
  let to: Dev | null;
  if (command === 'transfer') to = target;
  else {
    to = s.active;
    if (target !== to) return { error: 'not_active_device' };
  }
  if (!to) return { error: 'device_offline' };
  const reachable = command === 'transfer' ? w.server.connected[to] : isLive(w);
  if (!reachable) return { error: 'device_offline' };
  const id = `c${++w.server.nextCommand}`;
  const message: StreamMessage = { t: 'command', id, command, from, epoch: s.claims };
  if (w.server.connected[to] && w.clients[to].connected) w.clients[to].inbox.push(message);
  else w.server.held[to].push(message);
  return { id };
}

// ── client store ─────────────────────────────────────────────────────────────

function holdsSessionHere(c: Client, d: Dev): boolean {
  return c.claimPending || (c.session !== null && c.session.activeDeviceId === d); // store:327-332
}

const playsSessionHere = (c: Client) => c.loaded && c.playing; // store:343-349
const claiming = (c: Client) => c.claimPending || c.adopting !== null; // store:351-353

/** store:476-490 (arming is the `flush` event becoming enabled). */
function scheduleReport(
  c: Client,
  request: { claim?: boolean; inResponseTo?: string; stopped?: boolean }
): void {
  c.queued = {
    claim: (c.queued?.claim ?? false) || request.claim === true,
    inResponseTo: request.inResponseTo ?? c.queued?.inResponseTo ?? null,
    stopped: (c.queued?.stopped ?? false) || request.stopped === true
  };
}

/** store:652-658 */
function claim(c: Client, inResponseTo?: string, fixes: Fixes = NO_FIXES): void {
  c.claimPending = true;
  if (fixes.claimAnsweredOnce) c.claimGen++;
  scheduleReport(c, { claim: true, inResponseTo });
}

/** store:664-666 */
function onLocalChange(c: Client, d: Dev): void {
  if (holdsSessionHere(c, d)) scheduleReport(c, {});
}

/** store:418-435 */
function checkSuperseded(c: Client, d: Dev): void {
  const s = c.session;
  if (!s) return;
  if (!isSuperseded(s, d, playsSessionHere(c), claiming(c))) return;
  stepAside(c, d, s);
}

function stepAside(c: Client, d: Dev, s: PlaybackSession): void {
  c.playing = false; // localPlayback.pause()
  onLocalChange(c, d);
  if (c.transferringTo !== null && s.activeDeviceId === c.transferringTo) c.transferringTo = null;
}

/** store:437-454 */
function settleCommands(w: World, c: Client): void {
  const waiting = [...c.pending].sort((a, b) => a.seq - b.seq);
  const landed = new Set(
    landedCommands(
      c.session,
      waiting.map((e) => e.command)
    )
  );
  for (const entry of waiting) {
    const target = entry.command.targetDeviceId ?? '';
    if (!landed.has(entry.command.commandId) && entry.seq > (c.reachedSeq[target] ?? 0)) continue;
    checkLanded(w, c, entry);
    c.pending = c.pending.filter((e) => e !== entry);
    c.reachedSeq[target] = Math.max(c.reachedSeq[target] ?? 0, entry.seq);
    if (entry.command.command === 'transfer' && !playsSessionHere(c)) c.transferringTo = null;
  }
}

/** A command reported as landed was carried out by its target, or one sent after it was. */
function checkLanded(w: World, c: Client, entry: { command: PendingCommand; seq: number }): void {
  const target = entry.command.targetDeviceId!;
  const later = c.pending
    .filter((e) => e.command.targetDeviceId === target && e.seq >= entry.seq)
    .map((e) => e.command.commandId);
  const ran = w.ghost.executed[target].some(
    (id) => later.includes(id) || id === entry.command.commandId
  );
  const movedThere = entry.command.command === 'transfer' && w.server.session?.active === target;
  if (!ran && !movedThere)
    w.ghost.violations.push(
      `${entry.command.command} ${entry.command.commandId} to ${target} counted as landed, never carried out`
    );
}

/** store:357-372 */
function applySession(
  w: World,
  c: Client,
  d: Dev,
  next: PlaybackSession | null,
  kind: 'snapshot' | 'session'
): void {
  if (kind === 'session' && (!next || !shouldApplySession(next.version, c.lastVersion, 'session')))
    return;
  if (w.fixes.ignoreOlderSnapshot && next && c.lastVersion !== null && next.version < c.lastVersion)
    return;
  c.lastVersion = next?.version ?? null;
  c.session = next;
  settleCommands(w, c);
  checkSuperseded(c, d);
}

/** store:374-393 */
function onOverview(w: World, c: Client, d: Dev, session: PlaybackSession | null): void {
  applySession(w, c, d, session, 'snapshot');
  if (c.claimPending) {
    scheduleReport(c, { claim: true });
    return;
  }
  const say = snapshotReportFor(c.session, d, c.loaded);
  if (say === 'heartbeat') scheduleReport(c, {});
  else if (say === 'stopped') scheduleReport(c, { stopped: true });
}

/**
 * store:505-556, up to the POST. Returns the report to send, or null when nothing goes (the queue
 * is consumed either way).
 */
function takeReport(
  c: Client,
  d: Dev
): { claim: boolean; inResponseTo: string | null; isPlaying: boolean } | null {
  const request = c.queued;
  if (!request || c.inFlight) return null;
  const claimNow = request.claim || c.claimPending;
  c.queued = null;
  if (!c.loaded) {
    c.claimPending = false;
    const stopped =
      request.stopped &&
      !claimNow &&
      c.session &&
      snapshotReportFor(c.session, d, false) === 'stopped';
    return stopped ? { claim: false, inResponseTo: null, isPlaying: false } : null;
  }
  if (!claimNow && !request.inResponseTo && !holdsSessionHere(c, d)) return null;
  return { claim: claimNow, inResponseTo: request.inResponseTo, isPlaying: c.playing };
}

/** store:626-650 */
function handleStateResponse(
  w: World,
  c: Client,
  d: Dev,
  response: { accepted: boolean; session: PlaybackSession | null },
  wasClaim: boolean
): void {
  if (response.session) applySession(w, c, d, response.session, 'session');
  if (wasClaim) {
    checkSuperseded(c, d);
    return;
  }
  if (response.accepted) return;
  const s = response.session;
  if (s && s.activeDeviceId && s.activeDeviceId !== d) {
    if (isSuperseded(s, d, playsSessionHere(c), claiming(c))) stepAside(c, d, s);
  } else if (!s && playsSessionHere(c)) {
    claim(c, undefined, w.fixes);
  }
}

function effective(c: Client, d: Dev): PlaybackSession | null {
  return c.claimPending && c.session ? withLocalClaim(c.session, d, d) : c.session; // store:206-208
}

function modeOf(c: Client, d: Dev) {
  return deriveMode(effective(c, d), d, true); // store:207
}

/** store:905-921 */
function takeTransfer(c: Client, commandId: string): void {
  if (!c.session) return;
  c.loaded = true;
  c.playing = true;
  c.adopting = commandId;
}

/** store:864-899 */
function execute(w: World, c: Client, d: Dev, m: Extract<StreamMessage, { t: 'command' }>): void {
  w.ghost.executed[d].push(m.id);
  if (
    w.fixes.dropStaleCommands &&
    m.command !== 'transfer' &&
    (c.claimPending || m.epoch < c.claimEpoch)
  ) {
    scheduleReport(c, { inResponseTo: m.id });
    return;
  }
  if (m.command !== 'transfer' && w.ghost.staleFor[d].includes(m.id))
    w.ghost.violations.push(
      `${d} carried out a ${m.command} sent before a person last pressed Play there`
    );
  switch (m.command) {
    case 'pause':
      c.playing = false;
      onLocalChange(c, d);
      scheduleReport(c, { inResponseTo: m.id });
      break;
    case 'resume':
      if (!c.loaded) {
        takeTransfer(c, m.id);
        break;
      }
      c.playing = true;
      onLocalChange(c, d);
      scheduleReport(c, { inResponseTo: m.id });
      break;
    case 'next':
    case 'previous':
    case 'seek':
      onLocalChange(c, d);
      scheduleReport(c, { inResponseTo: m.id });
      break;
    case 'transfer':
      takeTransfer(c, m.id);
      break;
  }
}

/** store:761-810, with the server's answer arriving at once. */
function send(w: World, c: Client, d: Dev, command: PlaybackCommandName, target: Dev): void {
  const seq = ++w.commandSeq;
  const targetHeldSession = c.session?.activeDeviceId === target;
  const answer = serverCommand(w, d, command, target);
  if ('error' in answer) {
    if (command === 'transfer') c.transferringTo = null;
    onOverview(w, c, d, sessionDto(w)); // resync (store:456-466) applies the overview as a snapshot
    return;
  }
  if (command === 'transfer') w.ghost.owed[target] = true;
  c.pending.push({
    command: { commandId: answer.id, command, targetDeviceId: target, targetHeldSession },
    seq
  });
  settleCommands(w, c);
}

// ── events ───────────────────────────────────────────────────────────────────

export function enabled(w: World): Event[] {
  const out: Event[] = [];
  const devices = Object.keys(w.clients);
  for (const d of devices) {
    const c = w.clients[d];
    const mode = modeOf(c, d);
    out.push({ kind: 'intent', d });
    if (c.playing) out.push({ kind: 'localPause', d });
    if (mode !== 'local' && effective(c, d)) out.push({ kind: 'playHere', d });
    if (mode === 'remote')
      for (const command of ['pause', 'resume', 'next'] as const)
        out.push({ kind: 'remote', d, command });
    for (const to of devices) if (to !== d) out.push({ kind: 'transfer', d, to });
    if (c.queued && !c.inFlight) out.push({ kind: 'flush', d }, { kind: 'flushOffline', d });
    if (c.inFlight) out.push({ kind: 'respond', d });
    if (c.loaded && holdsSessionHere(c, d) && !c.queued) out.push({ kind: 'heartbeat', d });
    if (c.inbox.length) out.push({ kind: 'deliver', d });
    if (c.adopting)
      out.push(
        { kind: 'adopted', d, outcome: 'played' },
        { kind: 'adopted', d, outcome: 'blocked' }
      );
    if (c.pending.length) out.push({ kind: 'timeout', d });
    if (c.connected) out.push({ kind: 'blip', d }, { kind: 'disconnect', d });
    else out.push({ kind: 'reconnect', d });
  }
  return out;
}

export function apply(world: World, e: Event): World {
  const w = clone(world);
  if (USER_EVENTS.has(e.kind))
    w.ghost.lastPlay = e.kind === 'intent' || e.kind === 'playHere' ? e.d : null;
  if (e.kind === 'intent' || e.kind === 'playHere') {
    const onTheWay = [...w.clients[e.d].inbox, ...w.server.held[e.d]].flatMap((m) =>
      m.t === 'command' ? [m.id] : []
    );
    w.ghost.staleFor[e.d] = onTheWay;
  }
  const c = w.clients[e.d];
  const d = e.d;
  switch (e.kind) {
    case 'intent':
      c.loaded = true;
      c.playing = true;
      w.ghost.owed[d] = true;
      claim(c, undefined, w.fixes); // store:660-662
      break;
    case 'localPause':
      c.playing = false;
      onLocalChange(c, d);
      break;
    case 'playHere': {
      // store:726-744 (adoptHere's play() is called in the same task; listen counting is separate)
      c.loaded = true;
      c.playing = true;
      w.ghost.owed[d] = true;
      claim(c, undefined, w.fixes);
      break;
    }
    case 'remote': {
      const target = effective(c, d)?.activeDeviceId;
      if (target) send(w, c, d, e.command, target); // store:821-833
      break;
    }
    case 'transfer':
      c.transferringTo = e.to; // store:852-858
      send(w, c, d, 'transfer', e.to);
      break;
    case 'flush': {
      const report = takeReport(c, d);
      if (!report) break;
      const answer = serverReport(w, d, report);
      c.inFlight = {
        claim: report.claim,
        gen: c.claimGen,
        epoch: w.server.session?.claims ?? 0,
        ...answer
      };
      break;
    }
    case 'flushOffline': {
      const report = takeReport(c, d);
      if (!report) break;
      // A network failure: the claim stays pending and rides on the next report (store:550).
      break;
    }
    case 'respond': {
      const answer = c.inFlight!;
      c.inFlight = null;
      if (answer.claim) c.claimEpoch = Math.max(c.claimEpoch, answer.epoch);
      if (w.fixes.claimAnsweredOnce) {
        if (answer.claim && answer.gen === c.claimGen) {
          c.claimPending = false;
          if (c.queued) c.queued.claim = false;
        }
      } else if (answer.claim && !(c.queued?.claim ?? false)) c.claimPending = false; // store:540
      handleStateResponse(w, c, d, answer, answer.claim);
      break;
    }
    case 'heartbeat':
      scheduleReport(c, { claim: c.claimPending }); // store:1044-1048
      break;
    case 'deliver': {
      const m = c.inbox.shift()!;
      if (m.t === 'snapshot') onOverview(w, c, d, m.session);
      else if (m.t === 'session') applySession(w, c, d, m.session, 'session');
      else execute(w, c, d, m);
      break;
    }
    case 'adopted': {
      // store:913-920
      const commandId = c.adopting!;
      c.adopting = null;
      if (e.outcome === 'played') claim(c, commandId, w.fixes);
      else {
        c.playing = false;
        checkSuperseded(c, d);
      }
      break;
    }
    case 'timeout': {
      const entry = c.pending[0]; // store:798-808
      c.pending = c.pending.slice(1);
      if (entry.command.command === 'transfer' && c.transferringTo === entry.command.targetDeviceId)
        c.transferringTo = null;
      onOverview(w, c, d, sessionDto(w));
      break;
    }
    case 'blip':
      // A routine reconnect inside the grace: no new connection begins (coord:105-112).
      c.inbox = [];
      c.inbox.push({ t: 'snapshot', session: sessionDto(w) });
      for (const m of w.server.held[d]) c.inbox.push(m);
      w.server.held[d] = [];
      break;
    case 'disconnect': {
      const before = emitted(w);
      c.connected = false;
      c.inbox = [];
      w.server.connected[d] = false;
      evaluate(w, false, before); // coord:135-153
      break;
    }
    case 'reconnect': {
      // coord:95-133: a new connection; the reports before it no longer count.
      const before = emitted(w);
      c.connected = true;
      w.server.connected[d] = true;
      w.server.reported[d] = false;
      evaluate(w, false, before);
      c.inbox = [{ t: 'snapshot', session: sessionDto(w) }];
      for (const m of w.server.held[d]) c.inbox.push(m);
      w.server.held[d] = [];
      break;
    }
  }
  return w;
}

/** Nothing left to happen without a person: every stream open and drained, nothing queued or in flight. */
export function quiescent(w: World): boolean {
  return Object.entries(w.clients).every(
    ([d, c]) =>
      c.connected &&
      w.server.connected[d] &&
      c.inbox.length === 0 &&
      !c.queued &&
      !c.inFlight &&
      !c.adopting &&
      !c.claimPending &&
      c.pending.length === 0 &&
      w.server.held[d].length === 0
  );
}

export function stateKey(w: World): string {
  return JSON.stringify([
    w.fixes,
    w.server,
    w.clients,
    w.ghost.owed,
    w.ghost.lastPlay,
    w.ghost.staleFor
  ]);
}

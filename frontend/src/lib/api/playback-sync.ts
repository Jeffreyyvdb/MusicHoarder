import {
  ApiError,
  openReconnectingEventSource,
  requestJson,
  type ReconnectingEventSourceOptions
} from '#lib/api/core.ts';
import { API_PREFIX } from '#lib/library-requests.ts';
import {
  parseCommandEvent,
  parseDevicesEvent,
  parseEventData,
  parseOverview,
  parseSessionEvent,
  parseStateResponse,
  type DeviceKind,
  type PlaybackCommandEvent,
  type PlaybackCommandRequest,
  type PlaybackDevice,
  type PlaybackOverview,
  type PlaybackSession,
  type PlaybackStateReport,
  type PlaybackStateResponse
} from '#lib/playback-sync/wire.ts';

/** The account's session and its reachable devices, as they stand now. */
export async function fetchPlayback(): Promise<PlaybackOverview> {
  const raw = await requestJson<unknown>('/api/playback');
  return parseOverview(raw) ?? { session: null, devices: [] };
}

/** This device's report: a claim after a local play intent, else an update while it is active. */
export async function reportPlaybackState(
  report: PlaybackStateReport
): Promise<PlaybackStateResponse> {
  const raw = await requestJson<unknown>('/api/playback/state', {
    method: 'POST',
    body: JSON.stringify(report)
  });
  return parseStateResponse(raw);
}

/**
 * Ask the device holding the session (or, for `transfer`, the named one) to do something. Resolves
 * with the command id once the server has pushed it; whether it LANDED shows up later, as a session
 * whose `lastCommandId` is this id. 409 `device_offline` / `not_active_device` and 404 `no_session`
 * surface as an {@link ApiError} with that code.
 */
export async function sendPlaybackCommand(request: PlaybackCommandRequest): Promise<string> {
  const raw = await requestJson<{ commandId?: unknown }>('/api/playback/command', {
    method: 'POST',
    body: JSON.stringify(request)
  });
  if (typeof raw?.commandId !== 'string' || raw.commandId.length === 0) {
    throw new ApiError('The server did not return a command id.', null, 502);
  }
  return raw.commandId;
}

/** Who is listening on a playback stream, as its query string carries it. */
export interface PlaybackStreamDevice {
  deviceId: string;
  installId: string | null;
  name: string;
  kind: DeviceKind;
}

export interface PlaybackStreamHandlers {
  /** The first message of every connection: it replaces everything the client knew. */
  onSnapshot: (overview: PlaybackOverview) => void;
  onSession: (session: PlaybackSession) => void;
  onDevices: (devices: PlaybackDevice[]) => void;
  /** Only ever this device's own commands. */
  onCommand: (command: PlaybackCommandEvent) => void;
  /** The connection dropped (or ended, as it does every few minutes) and a new one is being made. */
  onConnecting?: () => void;
  /** The browser gave up on the connection; it is opened again after `retryInMs`. */
  onDown?: (retryInMs: number) => void;
}

export function playbackStreamUrl(device: PlaybackStreamDevice): string {
  const params = new URLSearchParams({
    deviceId: device.deviceId,
    name: device.name,
    kind: device.kind,
    client: 'web'
  });
  if (device.installId) params.set('installId', device.installId);
  return `${API_PREFIX}/api/playback/stream?${params}`;
}

/**
 * Open the account's playback stream through the same-origin proxy (no CORS, the session cookie
 * rides along) and keep it open. Each server event has its own `event:` name, so each gets its own
 * listener; a payload that fails validation is dropped rather than handed on.
 *
 * `EventSource` reconnects by itself after a dropped connection — and after the server's routine
 * end of every stream (it closes each one after a few minutes, sending `retry:` ~1 s with the
 * snapshot, so a vanished client does not stay listed): the `error` it fires then is still
 * CONNECTING, so that is left to the browser, with no backoff and no `onDown`. What it does NOT
 * do is retry an HTTP error (a proxy 504 while the API restarts, a 401 once the session is
 * revoked): it closes for good. That case is retried here, backing off 1 s → 30 s, and the
 * backoff resets once a snapshot proves the stream works.
 * The server's 15 s `ping` exists to keep proxies and Node's fetch from timing the stream out;
 * nothing listens for it. Returns the close function.
 */
export function openPlaybackStream(
  device: PlaybackStreamDevice,
  handlers: PlaybackStreamHandlers,
  options: ReconnectingEventSourceOptions = {}
): () => void {
  const data = (event: Event) => parseEventData((event as MessageEvent).data);

  return openReconnectingEventSource(
    playbackStreamUrl(device),
    (es, resetBackoff) => {
      es.addEventListener('error', () => handlers.onConnecting?.());
      es.addEventListener('snapshot', (event) => {
        const overview = parseOverview(data(event));
        if (!overview) return;
        resetBackoff();
        handlers.onSnapshot(overview);
      });
      es.addEventListener('session', (event) => {
        const session = parseSessionEvent(data(event));
        if (session) handlers.onSession(session);
      });
      es.addEventListener('devices', (event) => {
        const devices = parseDevicesEvent(data(event));
        if (devices) handlers.onDevices(devices);
      });
      es.addEventListener('command', (event) => {
        const command = parseCommandEvent(data(event));
        if (command) handlers.onCommand(command);
      });
    },
    {
      ...options,
      onDown: handlers.onDown ? (ms) => handlers.onDown?.(ms) : undefined
    }
  );
}

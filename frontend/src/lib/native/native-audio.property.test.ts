import * as fc from 'fast-check';
import { describe, expect, it, vi } from 'vitest';
import { NativeAudio, type RemoteCommand } from './native-audio.ts';

const TRACKS = ['a', 'b', 'c', 'd'].map((t) => `https://music.example/${t}`);

function makeDevice(atStart: unknown, ack: (id: number) => unknown = () => ({})) {
  const calls: { method: string; options: Record<string, unknown> }[] = [];
  const listeners = new Map<string, (data: unknown) => void>();
  return {
    calls,
    of: (method: string) => calls.filter((call) => call.method === method),
    emit: (event: string, data: unknown) => listeners.get(event)!(data),
    plugin: {
      call: async (method: string, options: Record<string, unknown> = {}) => {
        calls.push({ method, options });
        if (method === 'getState') return atStart;
        if (method === 'ackRemote') return ack(options.id as number);
        return {};
      },
      listen: (event: string, handler: (data: unknown) => void) =>
        void listeners.set(event, handler)
    }
  };
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

function stubPage() {
  vi.stubGlobal('document', { visibilityState: 'visible', addEventListener: vi.fn() });
  vi.stubGlobal('location', { href: 'https://music.example/overview' });
}

const deviceAtStart = fc.oneof(
  fc.constantFrom(null, {}),
  fc.array(fc.constantFrom(...TRACKS), { minLength: 1, maxLength: 5 }).chain((trail) =>
    fc.record({
      loadId: fc.integer({ min: 1, max: 1000 }),
      seq: fc.constant(40),
      trail: fc.constant(trail),
      index: fc.integer({ min: 0, max: trail.length - 1 }),
      status: fc.constantFrom('playing', 'paused', 'loading'),
      position: fc.integer({ min: 0, max: 199 }),
      duration: fc.constant(200),
      ended: fc.constant(false)
    })
  )
);

describe('the page and the device player (102d7482)', () => {
  it('a new page’s first load takes over a track the playing device is on or has played past, and sends any other', async () => {
    await fc.assert(
      fc.asyncProperty(
        deviceAtStart,
        fc.constantFrom(...TRACKS),
        fc.boolean(),
        async (state, url, autoplay) => {
          stubPage();
          const device = makeDevice(state);
          const audio = new NativeAudio(device.plugin, 'ios');
          audio.addEventListener('seeking', () => {});
          audio.src = url;
          audio.load();
          if (autoplay) void audio.play();
          await settle();
          await settle();

          const s = state as { trail?: string[]; index?: number; status?: string } | null;
          const at = s?.trail ? s.trail.lastIndexOf(url) : -1;
          const takesOver =
            s?.status !== 'paused' && s?.trail !== undefined && at >= 0 && at <= s.index!;
          expect(device.of('stop')).toHaveLength(0);
          expect(device.of('loadTrack').length > 0).toBe(!takesOver);
          if (!takesOver) expect(device.of('loadTrack')[0].options).toMatchObject({ url });
        }
      )
    );
  });

  it('a lock-screen command runs on the page exactly when the device has not already carried it out', async () => {
    const answer = fc.constantFrom('expired', 'fresh', 'empty', 'failed');
    const command = fc.constantFrom<RemoteCommand>('play', 'pause', 'next', 'previous');
    await fc.assert(
      fc.asyncProperty(
        fc.array(fc.tuple(command, answer), { minLength: 1, maxLength: 10 }),
        async (remotes) => {
          stubPage();
          const device = makeDevice({}, (id) => {
            const kind = remotes[id][1];
            if (kind === 'failed') throw new Error('bridge gone');
            return kind === 'expired'
              ? { expired: true }
              : kind === 'fresh'
                ? { expired: false }
                : null;
          });
          const audio = new NativeAudio(device.plugin, 'ios');
          const ran: RemoteCommand[] = [];
          audio.onRemote = (c) => ran.push(c);
          await settle();

          remotes.forEach(([c], id) => device.emit('remote', { id, command: c }));
          await settle();

          expect(device.of('ackRemote').map((call) => call.options.id)).toEqual(
            remotes.map((_, id) => id)
          );
          expect(ran).toEqual(remotes.filter(([, kind]) => kind !== 'expired').map(([c]) => c));
        }
      )
    );
  });
});

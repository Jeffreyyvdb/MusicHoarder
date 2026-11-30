import * as fc from 'fast-check';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { Haptic } from './haptics.ts';

// A Web Audio context that records the state its clock was in for every tone it starts, and that
// starts or parks only when the test says so (as WebKit starts one only at a touch's end, and
// Safari parks one in the background).
let started: string[] = [];
let contexts: FakeContext[] = [];

class FakeNode {
  constructor(private ctx: FakeContext) {}
  connect(next: unknown) {
    return next;
  }
  start() {
    started.push(this.ctx.state);
  }
  stop() {}
  frequency = { value: 0, setValueAtTime() {}, exponentialRampToValueAtTime() {} };
  gain = {
    value: 0,
    setValueAtTime() {},
    linearRampToValueAtTime() {},
    exponentialRampToValueAtTime() {}
  };
  Q = { value: 0 };
  playbackRate = { value: 1 };
  type = '';
  buffer: unknown = null;
}

class FakeContext {
  state: 'suspended' | 'running' | 'interrupted' | 'closed' = 'suspended';
  currentTime = 0;
  sampleRate = 48000;
  destination = {};
  private pending: (() => void)[] = [];
  constructor() {
    contexts.push(this);
  }
  resume() {
    if (this.state === 'running') return Promise.resolve();
    return new Promise<void>((resolve) => this.pending.push(resolve));
  }
  start() {
    this.state = 'running';
    this.pending.splice(0).forEach((resolve) => resolve());
  }
  park() {
    if (this.state === 'running') this.state = 'interrupted';
  }
  createGain() {
    return new FakeNode(this);
  }
  createOscillator() {
    return new FakeNode(this);
  }
  createBufferSource() {
    return new FakeNode(this);
  }
  createBiquadFilter() {
    return new FakeNode(this);
  }
  createBuffer(_channels: number, length: number) {
    return { getChannelData: () => new Float32Array(length) };
  }
}

let session: { type: string };

function stubPage(shell: boolean) {
  session = { type: 'auto' };
  vi.stubGlobal('localStorage', { getItem: () => 'on', setItem() {} });
  vi.stubGlobal('document', {
    documentElement: { dataset: { mhSkin: 'hardware' } },
    activeElement: null
  });
  vi.stubGlobal('navigator', { audioSession: session });
  vi.stubGlobal('window', {
    AudioContext: FakeContext,
    ...(shell ? { Capacitor: { isNativePlatform: () => true, getPlatform: () => 'ios' } } : {})
  });
}

async function load() {
  vi.resetModules();
  return import('./sound.ts');
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 0));

const haptic = fc.constantFrom<Haptic>(
  'selection',
  'light',
  'medium',
  'heavy',
  'soft',
  'rigid',
  'success',
  'warning',
  'error'
);

const action = fc.oneof(
  haptic.map((kind) => ({ kind: 'sound' as const, haptic: kind })),
  fc.constant({ kind: 'start' as const }),
  fc.constant({ kind: 'park' as const }),
  fc.constant({ kind: 'mute' as const }),
  fc.constant({ kind: 'unmute' as const }),
  fc.constant({ kind: 'settle' as const })
);

beforeEach(() => {
  started = [];
  contexts = [];
});

describe('hardware key sounds', () => {
  it('in the app shell, nothing makes an audio context or touches the audio session (559178f5, 913779e7)', async () => {
    await fc.assert(
      fc.asyncProperty(fc.array(action, { maxLength: 25 }), async (actions) => {
        started = [];
        contexts = [];
        stubPage(true);
        const sound = await load();
        for (const a of actions) {
          if (a.kind === 'sound') sound.soundFor(a.haptic);
          else if (a.kind === 'mute') sound.setSoundEnabled(false);
          else if (a.kind === 'unmute') sound.setSoundEnabled(true);
          else if (a.kind === 'settle') await flush();
        }
        await flush();
        expect(contexts).toEqual([]);
        expect(started).toEqual([]);
        expect(session.type).toBe('auto');
      }),
      { numRuns: 60 }
    );
  });

  it('every tone starts on a running clock, however presses, starts and parks interleave (af904ef1)', async () => {
    await fc.assert(
      fc.asyncProperty(fc.array(action, { maxLength: 25 }), async (actions) => {
        started = [];
        contexts = [];
        stubPage(false);
        const sound = await load();
        for (const a of actions) {
          if (a.kind === 'sound') sound.soundFor(a.haptic);
          else if (a.kind === 'start') contexts.at(-1)?.start();
          else if (a.kind === 'park') contexts.at(-1)?.park();
          else if (a.kind === 'mute') sound.setSoundEnabled(false);
          else if (a.kind === 'unmute') sound.setSoundEnabled(true);
          else await flush();
        }
        contexts.at(-1)?.start();
        await flush();
        expect(started.every((state) => state === 'running')).toBe(true);
      }),
      { numRuns: 60 }
    );
  });
});

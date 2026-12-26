// The Web Audio graph and audio element behind the ReplayGain and equalizer suites.
import { vi } from 'vitest';
import { FakeAudio } from './fake-audio';

/** An element with a loaded file, as the Web Audio path needs it. */
export class LoadedFakeAudio extends FakeAudio {
  override duration = 200;
  override readyState = 4;
  webkitCurrentPlaybackTargetIsWireless = false;
}

export class FakeBiquadFilterNode {
  type: BiquadFilterType = 'peaking';
  frequency = { value: 350 };
  Q = { value: 1 };
  gain = { value: 0 };
  connectedTo: unknown[] = [];
  connect(dest: unknown) {
    this.connectedTo.push(dest);
  }
}

export class FakeGainNode {
  gain = { value: 1 };
  connectedTo: unknown[] = [];
  connect(dest: unknown) {
    this.connectedTo.push(dest);
  }
}

export class FakeAudioContext {
  static instances: FakeAudioContext[] = [];
  state: AudioContextState = 'suspended';
  destination = { kind: 'destination' };
  biquadFilters: FakeBiquadFilterNode[] = [];
  gainNodes: FakeGainNode[] = [];
  sources: Array<{ el: HTMLAudioElement; connectedTo: unknown[] }> = [];
  resume = vi.fn(async () => {
    this.state = 'running';
  });
  createMediaElementSource = vi.fn((el: HTMLAudioElement) => {
    const src = {
      el,
      connectedTo: [] as unknown[],
      connect(dest: unknown) {
        this.connectedTo.push(dest);
      }
    };
    this.sources.push(src);
    return src;
  });
  createBiquadFilter = vi.fn(() => {
    const node = new FakeBiquadFilterNode();
    this.biquadFilters.push(node);
    return node;
  });
  createGain = vi.fn(() => {
    const node = new FakeGainNode();
    this.gainNodes.push(node);
    return node;
  });

  constructor() {
    FakeAudioContext.instances.push(this);
  }
}

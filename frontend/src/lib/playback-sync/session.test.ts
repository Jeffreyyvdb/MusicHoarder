import { describe, expect, it } from 'vitest';
import {
  adoptStart,
  commandLanded,
  deriveMode,
  deviceLabel,
  extrapolatePositionMs,
  isSuperseded,
  landedCommands,
  mayAutoResume,
  sessionLine,
  sessionPlace,
  shouldApplySession,
  showsSession,
  snapshotReportFor,
  type PlaybackMode
} from './session';
import type { PlaybackSession } from './wire';

const ME = 'me-000001';
const PHONE = 'phone-0001';

function session(overrides: Partial<PlaybackSession> = {}): PlaybackSession {
  return {
    version: 1,
    songId: 123,
    title: 'Nightswim',
    artist: 'R.E.M.',
    album: null,
    queue: [120, 123, 131],
    queueIndex: 1,
    positionMs: 83_000,
    durationMs: 215_000,
    isPlaying: true,
    playbackRate: 1,
    radioSeedId: 120,
    shuffle: false,
    activeDeviceId: PHONE,
    activeDeviceName: 'Safari on iPhone',
    live: true,
    lastCommandId: null,
    updatedAtUtc: null,
    ...overrides
  };
}

describe('deriveMode', () => {
  it('is local with no session, the feature off, or no id yet', () => {
    expect(deriveMode(null, ME, true)).toBe('local');
    expect(deriveMode(session(), ME, false)).toBe('local');
    expect(deriveMode(session(), null, true)).toBe('local');
  });

  it('is local while this device holds it, live or not', () => {
    expect(deriveMode(session({ activeDeviceId: ME }), ME, true)).toBe('local');
    expect(deriveMode(session({ activeDeviceId: ME, live: false }), ME, true)).toBe('local');
  });

  it('is remote while another reachable device holds it', () => {
    expect(deriveMode(session(), ME, true)).toBe('remote');
    expect(deriveMode(session({ isPlaying: false }), ME, true)).toBe('remote');
  });

  it('is remembered when the device holding it is gone (or there is none)', () => {
    expect(deriveMode(session({ live: false }), ME, true)).toBe('remembered');
    expect(deriveMode(session({ activeDeviceId: null, live: false }), ME, true)).toBe('remembered');
  });
});

describe('showsSession', () => {
  it('shows it in local mode only when nothing is loaded here', () => {
    expect(showsSession('local', session({ activeDeviceId: ME }), true)).toBe(false);
    expect(showsSession('local', session({ activeDeviceId: ME }), false)).toBe(true);
  });
});

describe('extrapolatePositionMs', () => {
  it('moves at the playback rate', () => {
    expect(extrapolatePositionMs(session({ playbackRate: 0.5 }), 0, 10_000)).toBe(88_000);
    expect(extrapolatePositionMs(session({ playbackRate: 0 }), 0, 1000)).toBe(84_000);
  });

  it('runs on without a known duration', () => {
    expect(extrapolatePositionMs(session({ durationMs: null }), 0, 500_000)).toBe(583_000);
  });
});

describe('isSuperseded', () => {
  it('is when another device holds it while this one plays', () => {
    expect(isSuperseded(session(), ME, true, false)).toBe(true);
  });

  it("is not while paused (or playing a share link's track), holding it, or claiming it", () => {
    expect(isSuperseded(session(), ME, false, false)).toBe(false);
    expect(isSuperseded(session({ activeDeviceId: ME }), ME, true, false)).toBe(false);
    expect(isSuperseded(session(), ME, true, true)).toBe(false);
  });
});

describe('mayAutoResume', () => {
  it('resumes with no session, or when this device still holds it', () => {
    expect(mayAutoResume(null, ME)).toBe(true);
    expect(mayAutoResume(session({ activeDeviceId: ME }), ME)).toBe(true);
  });

  it('resumes when the session elsewhere is only remembered', () => {
    expect(mayAutoResume(session({ live: false }), ME)).toBe(true);
  });

  it('stays quiet while another device is live, even paused', () => {
    expect(mayAutoResume(session(), ME)).toBe(false);
    expect(mayAutoResume(session({ isPlaying: false }), ME)).toBe(false);
  });
});

// Case for case with Android's `snapshotReportFor` (PlaybackSyncTest).
describe('snapshotReportFor', () => {
  it('a holder with the session loaded reports at once, playing or not', () => {
    expect(snapshotReportFor(session({ activeDeviceId: ME }), ME, true)).toBe('heartbeat');
    expect(snapshotReportFor(session({ activeDeviceId: ME, isPlaying: false }), ME, true)).toBe(
      'heartbeat'
    );
  });

  it('a holder with nothing of it loaded, while it still says playing here, says it stopped', () => {
    // Back within the server's reconnect grace: the server cannot tell, and would keep the session
    // playing a minute past where the music stopped.
    expect(snapshotReportFor(session({ activeDeviceId: ME, isPlaying: true }), ME, false)).toBe(
      'stopped'
    );
    // Already paused (or frozen by the server): nothing to put right.
    expect(snapshotReportFor(session({ activeDeviceId: ME, isPlaying: false }), ME, false)).toBe(
      'none'
    );
  });

  it("another device's session, or none, asks nothing of this one", () => {
    expect(snapshotReportFor(session(), ME, true)).toBe('none');
    expect(snapshotReportFor(session(), ME, false)).toBe('none');
    expect(snapshotReportFor(null, ME, false)).toBe('none');
    // Before this tab knows its id, no session can name it.
    expect(snapshotReportFor(session({ activeDeviceId: null }), null, false)).toBe('none');
  });
});

describe('commandLanded', () => {
  const pause = {
    commandId: 'c1',
    command: 'pause' as const,
    targetDeviceId: PHONE,
    targetHeldSession: true
  };

  it('lands on its acknowledgement', () => {
    expect(commandLanded(session({ lastCommandId: 'c1' }), pause)).toBe(true);
    expect(commandLanded(session({ lastCommandId: 'c0' }), pause)).toBe(false);
    expect(commandLanded(null, pause)).toBe(false);
  });

  it('a transfer lands when the target holds the session', () => {
    const transfer = {
      commandId: 'c2',
      command: 'transfer' as const,
      targetDeviceId: 'tv-000001',
      targetHeldSession: false
    };
    expect(commandLanded(session({ activeDeviceId: 'tv-000001' }), transfer)).toBe(true);
    expect(commandLanded(session(), transfer)).toBe(false);
    // Only a transfer lands that way.
    expect(commandLanded(session(), { ...pause, targetDeviceId: PHONE })).toBe(false);
  });

  it('a transfer to the device that already held the session lands only on its acknowledgement', () => {
    // The phone is the remembered holder, back online with nothing loaded: the session names it
    // before the transfer has done anything there.
    const transfer = {
      commandId: 'c3',
      command: 'transfer' as const,
      targetDeviceId: PHONE,
      targetHeldSession: true
    };
    expect(commandLanded(session({ live: false, isPlaying: false }), transfer)).toBe(false);
    expect(commandLanded(session({ live: true }), transfer)).toBe(false);
    // Its claim answers the transfer by id.
    expect(commandLanded(session({ live: true, lastCommandId: 'c3' }), transfer)).toBe(true);
  });
});

describe('landedCommands', () => {
  const next = (commandId: string, targetDeviceId: string | null = PHONE) => ({
    commandId,
    command: 'next' as const,
    targetDeviceId,
    targetHeldSession: true
  });

  it('never settles a command sent after the one that landed, nor one to another device', () => {
    const pending = [next('c1', 'tv-000001'), next('c2'), next('c3')];
    expect(landedCommands(session({ lastCommandId: 'c2' }), pending)).toEqual(['c2']);
    expect(landedCommands(session({ lastCommandId: 'c0' }), pending)).toEqual([]);
    expect(landedCommands(null, pending)).toEqual([]);
  });
});

describe('labels', () => {
  const tab = { deviceId: 'tab-000002', installId: 'inst-0001', name: 'Safari on Mac' };
  const phone = { deviceId: PHONE, installId: 'inst-0002', name: 'Safari on iPhone' };

  it('names this device, another tab of this browser, and the rest', () => {
    expect(deviceLabel({ ...tab, deviceId: ME }, ME, 'inst-0001')).toBe('This device');
    expect(deviceLabel(tab, ME, 'inst-0001')).toBe('Another tab');
    expect(deviceLabel(phone, ME, 'inst-0001')).toBe('Safari on iPhone');
    expect(deviceLabel(tab, ME, null)).toBe('Safari on Mac');
  });

  it('names only the place for the narrow slot, inside the full line', () => {
    const cases: [PlaybackMode, Partial<PlaybackSession>, boolean, string][] = [
      ['remote', {}, false, 'iPhone'],
      ['remote', { activeDeviceName: 'MusicHoarder on Android tablet' }, false, 'Android tablet'],
      ['remote', { activeDeviceName: 'Samsung Internet on Android' }, false, 'Android'],
      // Another client's own name stays whole, " on " or not.
      ['remote', { activeDeviceName: 'Speaker on desk' }, false, 'Speaker on desk'],
      ['remembered', { activeDeviceName: 'Pixel 9' }, false, 'Pixel 9'],
      ['remote', {}, true, 'Another tab'],
      ['remote', { activeDeviceName: ' ' }, false, 'Another device'],
      ['remembered', { activeDeviceName: null }, false, 'Last played']
    ];
    for (const [mode, fields, sameBrowser, place] of cases) {
      expect(sessionPlace(mode, session(fields), sameBrowser)).toBe(place);
      const line = sessionLine(mode, session(fields), sameBrowser) ?? '';
      expect(line.toLowerCase()).toContain(place.toLowerCase());
    }
    expect(sessionPlace('local', session(), false)).toBeNull();
    expect(sessionPlace('remote', null, false)).toBeNull();
  });
});

describe('adoptStart', () => {
  it('next moves one on from the top, or stays at the end', () => {
    expect(adoptStart(1, 3, 42_000, 'next')).toEqual({ index: 2, positionMs: 0 });
    expect(adoptStart(2, 3, 42_000, 'next')).toEqual({ index: 2, positionMs: 42_000 });
  });

  it('previous restarts past 3 s, else steps back (restarting the first item)', () => {
    expect(adoptStart(1, 3, 42_000, 'previous')).toEqual({ index: 1, positionMs: 0 });
    expect(adoptStart(1, 3, 1_000, 'previous')).toEqual({ index: 0, positionMs: 0 });
    expect(adoptStart(0, 3, 1_000, 'previous')).toEqual({ index: 0, positionMs: 0 });
  });
});

describe('shouldApplySession', () => {
  it('takes a session event only when it is newer, and always takes a snapshot', () => {
    expect(shouldApplySession(5, 5, 'session')).toBe(false);
    expect(shouldApplySession(4, 5, 'session')).toBe(false);
    expect(shouldApplySession(6, 5, 'session')).toBe(true);
    expect(shouldApplySession(1, null, 'session')).toBe(true);
    expect(shouldApplySession(4, 5, 'snapshot')).toBe(true);
  });
});

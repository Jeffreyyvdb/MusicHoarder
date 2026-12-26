import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { PlayerSong, RepeatMode } from '#lib/stores/player.svelte.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/state', () => ({
  page: { url: new URL('http://localhost/'), data: {} },
  updated: { current: false }
}));

interface MockPlayerState {
  currentSong: PlayerSong | null;
  upNext: PlayerSong[];
  repeat: RepeatMode;
  repeatLoop: PlayerSong[];
  upNextAddedFrom: number;
  upNextAdded: number;
  queueEditable: boolean;
}

const mockState: MockPlayerState = {
  currentSong: null,
  upNext: [],
  repeat: 'off',
  repeatLoop: [],
  upNextAddedFrom: 0,
  upNextAdded: 0,
  queueEditable: true
};

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    get currentSong() {
      return mockState.currentSong;
    },
    get upNext() {
      return mockState.upNext;
    },
    get upNextLength() {
      return mockState.upNext.length;
    },
    upNextSlice(limit: number) {
      return limit <= 0 ? [] : mockState.upNext.slice(0, limit);
    },
    get repeat() {
      return mockState.repeat;
    },
    get repeatLoop() {
      return mockState.repeatLoop;
    },
    get repeatLoopLength() {
      return mockState.repeatLoop.length;
    },
    repeatLoopSlice(limit: number) {
      return limit <= 0 ? [] : mockState.repeatLoop.slice(0, limit);
    },
    get upNextAddedFrom() {
      return mockState.upNextAddedFrom;
    },
    get upNextAdded() {
      return mockState.upNextAdded;
    },
    get queueEditable() {
      return mockState.queueEditable;
    },
    moveInQueue: vi.fn(),
    removeFromQueue: vi.fn(),
    restoreRemovedFromQueue: vi.fn(),
    clearAddedToQueue: vi.fn(() => []),
    restoreAddedToQueue: vi.fn(() => false),
    skipToInQueue: vi.fn(),
    skipToRepeatLoop: vi.fn()
  }
}));

const { default: NowPlayingQueue } = await import('./NowPlayingQueue.svelte');

function makeSong(id: number, title = `Track ${id}`): PlayerSong {
  return {
    id,
    title,
    artist: 'The Band',
    album: 'Nightscapes',
    coverUrl: null,
    streamUrl: `/api/songs/${id}/stream`
  };
}

function renderQueue(wide = false): string {
  return render(NowPlayingQueue, { props: { wide } }).body;
}

describe('NowPlayingQueue repeat states', () => {
  beforeEach(() => {
    mockState.currentSong = makeSong(6, 'Midnight Drive');
    mockState.upNext = [];
    mockState.repeat = 'off';
    mockState.repeatLoop = [];
    mockState.upNextAddedFrom = 0;
    mockState.upNextAdded = 0;
    mockState.queueEditable = true;
  });

  it('shows "Nothing up next" on the last track when Repeat is off', () => {
    const body = renderQueue();
    expect(body).toContain('Now playing');
    expect(body).toContain('Midnight Drive');
    expect(body).toContain('Nothing up next');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Repeating this song');
  });

  it('shows read-only "Repeating from start" and hides "Nothing up next" on the last track under Repeat All', () => {
    mockState.repeat = 'all';
    mockState.repeatLoop = [
      makeSong(1, 'City Lights'),
      makeSong(2, 'Neon Rain'),
      makeSong(3, 'Silver Highway')
    ];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body).toMatch(/<h3\b[^>]*>[\s\S]*Repeating from start[\s\S]*<\/h3>/);
    expect(body).toContain('aria-label="Repeating from start"');
    expect(body).toContain('City Lights');
    expect(body).toContain('Neon Rain');
    expect(body).toContain('Silver Highway');
    // Loop preview rows are read-only: no drag handles or queue row menus.
    expect(body).not.toContain('data-queue-handle=');
    expect(body).not.toContain('data-queue-menu=');
  });

  it('shows editable "Up next" rows before read-only "Repeating from start" rows mid-queue under Repeat All', () => {
    mockState.repeat = 'all';
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];
    mockState.repeatLoop = [makeSong(1, 'City Lights'), makeSong(2, 'Neon Rain')];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body.indexOf('Up next')).toBeLessThan(body.indexOf('Repeating from start'));
    // Editable row has handle, loop preview rows do not.
    expect(body.match(/data-queue-handle=/g) ?? []).toHaveLength(1);
    expect(body).toContain('Dawn Chorus');
    expect(body).toContain('City Lights');
  });

  it('shows the single track under "Repeating from start" on a one-track queue with Repeat All', () => {
    mockState.currentSong = makeSong(1, 'Solo Track');
    mockState.repeat = 'all';
    mockState.repeatLoop = [makeSong(1, 'Solo Track')];

    const body = renderQueue();
    expect(body).not.toContain('Nothing up next');
    expect(body).toContain('Repeating from start');
    expect(body).toContain('Play Solo Track by The Band now');
  });

  it('paginates long Repeat All loop previews with "Show more"', () => {
    mockState.repeat = 'all';
    mockState.repeatLoop = Array.from({ length: 120 }, (_, i) => makeSong(i + 1));

    const body = renderQueue();
    expect(body).toContain('Repeating from start');
    expect(body).toContain('and 20 more songs');
    expect(body).toContain('Show more');
  });

  it('shows the Repeat One cue inside "Now playing" and hides "Nothing up next" when upNext is empty', () => {
    mockState.repeat = 'one';
    mockState.upNext = [];

    const body = renderQueue();
    expect(body).toContain('Now playing');
    expect(body).toContain('Repeating this song');
    expect(body).not.toContain('Nothing up next');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Plays after repeat ends');
  });

  it('clarifies that remaining upcoming tracks play after Repeat One turns off', () => {
    mockState.repeat = 'one';
    mockState.upNext = [makeSong(7, 'Dawn Chorus')];

    const body = renderQueue();
    expect(body).toContain('Repeating this song');
    expect(body).toContain('Up next');
    expect(body).toContain('Plays after repeat ends');
    expect(body).toContain('Dawn Chorus');
  });

  it('preserves the remote-session empty state when playing on another device', () => {
    mockState.repeat = 'off';
    mockState.repeatLoop = [];
    mockState.upNext = [];
    mockState.queueEditable = false;

    const body = renderQueue();
    expect(body).toContain('Nothing up next');
    expect(body).toContain('This music is playing on another device, and its queue is there.');
    expect(body).not.toContain('Repeating from start');
    expect(body).not.toContain('Repeating this song');
  });
});

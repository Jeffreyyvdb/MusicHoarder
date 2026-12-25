import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api/songs.ts';
import type { PlayerSong } from '#lib/stores/player.svelte.ts';

const { toastMock, canPlayMock, addToQueueMock, addManyToQueueMock } = vi.hoisted(() => ({
  toastMock: vi.fn(),
  canPlayMock: vi.fn<(id: number) => boolean>(() => true),
  addToQueueMock: vi.fn<(song: PlayerSong, where?: 'next' | 'last') => string>(() => 'queued'),
  addManyToQueueMock: vi.fn<(songs: readonly PlayerSong[], where?: 'next' | 'last') => string>(
    () => 'queued'
  )
}));

vi.mock('svelte-sonner', () => ({
  toast: toastMock
}));

vi.mock('#lib/stores/offline.svelte.ts', () => ({
  offlineStore: {
    canPlay: (id: number) => canPlayMock(id)
  }
}));

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    currentSong: null,
    addToQueue: addToQueueMock,
    addManyToQueue: addManyToQueueMock
  }
}));

vi.mock('#lib/stores/song-detail.svelte.ts', () => ({
  songDetail: {
    open: vi.fn()
  }
}));

import { queueSongs } from './queue-actions.ts';

function makeSong(id: number, title: string): ApiSong {
  return {
    id,
    title,
    artist: 'Daft Punk',
    album: 'Discovery',
    fileName: `${title}.flac`,
    durationSeconds: 200
  } as ApiSong;
}

describe('queueSongs', () => {
  beforeEach(() => {
    toastMock.mockReset();
    canPlayMock.mockReset().mockReturnValue(true);
    addToQueueMock.mockReset().mockReturnValue('queued');
    addManyToQueueMock.mockReset().mockReturnValue('queued');
  });

  it('queues multiple playable tracks in order and emits one summary toast', () => {
    const songs = [
      makeSong(1, 'One More Time'),
      makeSong(2, 'Aerodynamic'),
      makeSong(3, 'Digital Love')
    ];

    const queued = queueSongs(songs, 'next');

    expect(queued).toBe(3);
    expect(addManyToQueueMock).toHaveBeenCalledTimes(1);
    const [entries, where] = addManyToQueueMock.mock.calls[0];
    expect(entries.map((e) => e.id)).toEqual([1, 2, 3]);
    expect(where).toBe('next');
    expect(toastMock).toHaveBeenCalledTimes(1);
    expect(toastMock).toHaveBeenCalledWith(
      'Playing next',
      expect.objectContaining({
        id: 'mh-queue-add',
        description: '3 tracks'
      })
    );
  });

  it('filters out tracks unavailable offline before queuing', () => {
    canPlayMock.mockImplementation((id) => id !== 2);
    const songs = [makeSong(1, 'One'), makeSong(2, 'Offline'), makeSong(3, 'Three')];

    const queued = queueSongs(songs, 'last');

    expect(queued).toBe(2);
    const [entries, where] = addManyToQueueMock.mock.calls[0];
    expect(entries.map((e) => e.id)).toEqual([1, 3]);
    expect(where).toBe('last');
    expect(toastMock).toHaveBeenCalledTimes(1);
    expect(toastMock).toHaveBeenCalledWith(
      'Added to queue',
      expect.objectContaining({
        description: '2 tracks'
      })
    );
  });

  it('does nothing when no selected tracks are playable', () => {
    canPlayMock.mockReturnValue(false);
    const queued = queueSongs([makeSong(1, 'One'), makeSong(2, 'Two')], 'last');

    expect(queued).toBe(0);
    expect(addManyToQueueMock).not.toHaveBeenCalled();
    expect(addToQueueMock).not.toHaveBeenCalled();
    expect(toastMock).not.toHaveBeenCalled();
  });
});

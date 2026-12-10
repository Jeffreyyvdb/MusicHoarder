import { describe, expect, it } from 'vitest';
import {
  lyricsAvailability,
  lyricsOnNextSong,
  mediaPress,
  videoAvailability
} from './media-availability.ts';

const noLyrics = {
  hasLyrics: false,
  busy: false,
  instrumental: false,
  canRecheck: true,
  canEnhance: true
};

describe('lyricsAvailability', () => {
  it('opens the mode when the song has lyrics, whatever the account can do', () => {
    expect(
      lyricsAvailability({ ...noLyrics, hasLyrics: true, canRecheck: false, canEnhance: false })
    ).toBe('ready');
  });

  it('opens the mode while an AI run is in progress so its progress shows', () => {
    expect(lyricsAvailability({ ...noLyrics, busy: true })).toBe('ready');
  });

  it('offers to fetch or generate when there are none and the account can do either', () => {
    expect(lyricsAvailability(noLyrics)).toBe('offer');
    expect(lyricsAvailability({ ...noLyrics, canEnhance: false })).toBe('offer');
    expect(lyricsAvailability({ ...noLyrics, canRecheck: false })).toBe('offer');
  });

  it('has nothing to show when the account can do neither', () => {
    expect(lyricsAvailability({ ...noLyrics, canRecheck: false, canEnhance: false })).toBe('none');
  });

  it('has nothing to show for an instrumental, even for an account that could fetch', () => {
    expect(lyricsAvailability({ ...noLyrics, instrumental: true })).toBe('none');
  });
});

describe('videoAvailability', () => {
  it('opens the mode when a clip is playable', () => {
    expect(videoAvailability({ playable: true, settled: true, canManage: false })).toBe('ready');
  });

  it('offers to find one once the server has answered and the account can manage videos', () => {
    expect(videoAvailability({ playable: false, settled: true, canManage: true })).toBe('offer');
  });

  it('has nothing to show until the server has answered for this song', () => {
    expect(videoAvailability({ playable: false, settled: false, canManage: true })).toBe('none');
  });

  it('has nothing to show for an account that cannot manage videos', () => {
    expect(videoAvailability({ playable: false, settled: true, canManage: false })).toBe('none');
  });
});

describe('lyricsOnNextSong', () => {
  it('waits for the next song’s own lyrics answer before leaving Lyrics', () => {
    // A cached library row can say "no lyrics" for a song the server has lyrics for.
    expect(lyricsOnNextSong({ lyrics: 'offer', settled: false })).toBe('wait');
    expect(lyricsOnNextSong({ lyrics: 'none', settled: false })).toBe('wait');
    expect(lyricsOnNextSong({ lyrics: 'ready', settled: false })).toBe('wait');
  });

  it('stays for a song that has lyrics, and leaves for one that has none', () => {
    expect(lyricsOnNextSong({ lyrics: 'ready', settled: true })).toBe('stay');
    expect(lyricsOnNextSong({ lyrics: 'offer', settled: true })).toBe('leave');
    expect(lyricsOnNextSong({ lyrics: 'none', settled: true })).toBe('leave');
  });
});

describe('mediaPress', () => {
  it('toggles the mode when the song has the media', () => {
    expect(mediaPress('ready', false)).toBe('toggle');
  });

  it('asks first when the media could be fetched or generated', () => {
    expect(mediaPress('offer', false)).toBe('offer');
  });

  it('explains instead of doing nothing when there is none', () => {
    expect(mediaPress('none', false)).toBe('explain');
  });

  it('turns an open mode off, whatever the song has', () => {
    expect(mediaPress('ready', true)).toBe('toggle');
    expect(mediaPress('offer', true)).toBe('toggle');
    expect(mediaPress('none', true)).toBe('toggle');
  });
});

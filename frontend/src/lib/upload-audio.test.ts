import { describe, expect, it } from 'vitest';
import {
  SUPPORTED_AUDIO_EXTENSIONS,
  audioFileExtension,
  formatUploadBytes,
  isSupportedAudioFile,
  parseUploadError
} from './upload-audio.ts';

describe('upload-audio helpers', () => {
  it('accepts all nine scanner-supported audio extensions case-insensitively', () => {
    for (const ext of SUPPORTED_AUDIO_EXTENSIONS) {
      expect(isSupportedAudioFile(`track${ext}`)).toBe(true);
      expect(isSupportedAudioFile(`TRACK${ext.toUpperCase()}`)).toBe(true);
    }
  });

  it('rejects non-audio files and files without extensions', () => {
    for (const name of ['cover.jpg', 'notes.txt', 'archive.zip', 'README', '.flac', 'song.']) {
      expect(isSupportedAudioFile(name), name).toBe(false);
    }
  });

  it('extracts extensions safely even with path separators', () => {
    expect(audioFileExtension('../../album/01 - Track.FLAC')).toBe('.flac');
    expect(audioFileExtension('C:\\Music\\track.mp3')).toBe('.mp3');
  });

  it('formats byte sizes cleanly', () => {
    expect(formatUploadBytes(0)).toBe('0 B');
    expect(formatUploadBytes(512)).toBe('512 B');
    expect(formatUploadBytes(1536)).toBe('1.5 KB');
    expect(formatUploadBytes(38.4 * 1024 * 1024)).toBe('38.4 MB');
  });

  it('parses structured and fallback upload errors', () => {
    const jsonErr = parseUploadError(
      413,
      JSON.stringify({
        error: 'file_too_large',
        message: 'File exceeds the maximum upload size (300 MB).'
      })
    );
    expect(jsonErr.status).toBe(413);
    expect(jsonErr.code).toBe('file_too_large');
    expect(jsonErr.message).toBe('File exceeds the maximum upload size (300 MB).');

    const fallback413 = parseUploadError(413, '<html>413 Request Entity Too Large</html>');
    expect(fallback413.status).toBe(413);
    expect(fallback413.message).toContain('maximum upload size');

    const fallback422 = parseUploadError(422, '');
    expect(fallback422.message).toBe('Unsupported format');
  });
});

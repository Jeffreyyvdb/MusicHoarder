import { beforeEach, describe, expect, it } from 'vitest';
import { uploadAudioDialog } from './upload-audio-dialog.svelte.ts';

describe('uploadAudioDialog', () => {
  beforeEach(() => {
    uploadAudioDialog.close();
  });

  it('opens empty when called without files', () => {
    uploadAudioDialog.open();
    expect(uploadAudioDialog.isOpen).toBe(true);
    expect(uploadAudioDialog.pendingFiles).toEqual([]);
  });

  it('queues dropped files and clears them once consumed', () => {
    const file = new File(['abc'], '01 - Midnight City.flac', { type: 'audio/flac' });
    const before = uploadAudioDialog.seq;

    uploadAudioDialog.open({ initialFiles: [file] });
    expect(uploadAudioDialog.isOpen).toBe(true);
    expect(uploadAudioDialog.seq).toBe(before + 1);

    const consumed = uploadAudioDialog.consumePendingFiles();
    expect(consumed).toEqual([file]);
    expect(uploadAudioDialog.consumePendingFiles()).toEqual([]);
  });

  it('clears pending files on close', () => {
    const file = new File(['abc'], 'track.mp3', { type: 'audio/mpeg' });
    uploadAudioDialog.open({ initialFiles: [file] });
    uploadAudioDialog.isOpen = false;
    expect(uploadAudioDialog.isOpen).toBe(false);
    expect(uploadAudioDialog.pendingFiles).toEqual([]);
  });
});

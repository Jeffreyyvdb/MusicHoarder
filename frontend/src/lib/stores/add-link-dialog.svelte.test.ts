import { beforeEach, describe, expect, it, vi } from 'vitest';
import { addLinkDialog } from './add-link-dialog.svelte';

describe('addLinkDialog', () => {
  beforeEach(() => {
    addLinkDialog.close();
  });

  it('starts closed with no initialUrl or callback', () => {
    expect(addLinkDialog.isOpen).toBe(false);
    expect(addLinkDialog.initialUrl).toBeNull();
    expect(addLinkDialog.onPlaylistSubscribed).toBeUndefined();
  });

  it('opens with optional initialUrl and onPlaylistSubscribed callback', () => {
    const onPlaylistSubscribed = vi.fn();
    const before = addLinkDialog.seq;

    addLinkDialog.open({
      initialUrl: 'https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M',
      onPlaylistSubscribed
    });

    expect(addLinkDialog.isOpen).toBe(true);
    expect(addLinkDialog.initialUrl).toBe(
      'https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M'
    );
    expect(addLinkDialog.onPlaylistSubscribed).toBe(onPlaylistSubscribed);
    expect(addLinkDialog.seq).toBe(before + 1);
  });

  it('clears initialUrl and callback when closed via close() or isOpen setter', () => {
    const onPlaylistSubscribed = vi.fn();
    addLinkDialog.open({
      initialUrl: 'https://youtu.be/dQw4w9WgXcQ',
      onPlaylistSubscribed
    });

    addLinkDialog.isOpen = false;

    expect(addLinkDialog.isOpen).toBe(false);
    expect(addLinkDialog.initialUrl).toBeNull();
    expect(addLinkDialog.onPlaylistSubscribed).toBeUndefined();
  });

  it('bumps seq on every open call so reopening with the same URL still resolves', () => {
    const url = 'https://open.spotify.com/track/5W3cjX2J3tjhG8zb6u0qHn';
    addLinkDialog.open({ initialUrl: url });
    const first = addLinkDialog.seq;
    addLinkDialog.close();
    addLinkDialog.open({ initialUrl: url });
    expect(addLinkDialog.seq).toBe(first + 1);
  });
});

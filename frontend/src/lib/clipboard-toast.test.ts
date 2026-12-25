import { afterEach, describe, expect, it, vi } from 'vitest';
import { toast } from 'svelte-sonner';
import { copyToClipboardWithToast } from './clipboard-toast.ts';

const originalClipboardDescriptor = Object.getOwnPropertyDescriptor(navigator, 'clipboard');

function mockClipboard(clipboard: { writeText: (value: string) => Promise<void> } | undefined) {
  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: clipboard
  });
}

afterEach(() => {
  vi.restoreAllMocks();
  if (originalClipboardDescriptor) {
    Object.defineProperty(navigator, 'clipboard', originalClipboardDescriptor);
  } else {
    Reflect.deleteProperty(navigator, 'clipboard');
  }
});

describe('copyToClipboardWithToast', () => {
  it('writes value to clipboard and shows a success toast', async () => {
    const writeText = vi.fn().mockResolvedValueOnce(undefined);
    mockClipboard({ writeText });
    const successSpy = vi.spyOn(toast, 'success').mockImplementation(() => '');
    const errorSpy = vi.spyOn(toast, 'error').mockImplementation(() => '');

    const ok = await copyToClipboardWithToast('Track path', '/music/track.flac');

    expect(ok).toBe(true);
    expect(writeText).toHaveBeenCalledExactlyOnceWith('/music/track.flac');
    expect(successSpy).toHaveBeenCalledExactlyOnceWith('Track path copied');
    expect(errorSpy).not.toHaveBeenCalled();
  });

  it('shows an error toast when clipboard write rejects', async () => {
    const writeText = vi.fn().mockRejectedValueOnce(new Error('Permission denied'));
    mockClipboard({ writeText });
    const successSpy = vi.spyOn(toast, 'success').mockImplementation(() => '');
    const errorSpy = vi.spyOn(toast, 'error').mockImplementation(() => '');

    const ok = await copyToClipboardWithToast('Fingerprint', 'abc123');

    expect(ok).toBe(false);
    expect(writeText).toHaveBeenCalledExactlyOnceWith('abc123');
    expect(successSpy).not.toHaveBeenCalled();
    expect(errorSpy).toHaveBeenCalledExactlyOnceWith('Could not copy to the clipboard');
  });

  it('shows an error toast when navigator.clipboard is unavailable', async () => {
    mockClipboard(undefined);
    const successSpy = vi.spyOn(toast, 'success').mockImplementation(() => '');
    const errorSpy = vi.spyOn(toast, 'error').mockImplementation(() => '');

    const ok = await copyToClipboardWithToast('ISRC', 'USRC17607839');

    expect(ok).toBe(false);
    expect(successSpy).not.toHaveBeenCalled();
    expect(errorSpy).toHaveBeenCalledExactlyOnceWith('Could not copy to the clipboard');
  });
});

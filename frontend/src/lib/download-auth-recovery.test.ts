import { beforeEach, describe, expect, it, vi } from 'vitest';
import type { DownloadLibrary } from '#lib/native/downloads.ts';

const gotoMock = vi.fn();
const toastFn = vi.fn();
const toastError = vi.fn();
const fetchCurrentUserMock = vi.fn();
const openMock = vi.fn();

let mockLibrary: DownloadLibrary = {
  songs: new Map(),
  collections: [],
  bytes: 0,
  waitsForWifi: false
};

vi.mock('$app/navigation', () => ({ goto: (...args: unknown[]) => gotoMock(...args) }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign((...args: unknown[]) => toastFn(...args), {
    error: (...args: unknown[]) => toastError(...args)
  })
}));
vi.mock('#lib/api-client.ts', () => ({
  fetchCurrentUser: () => fetchCurrentUserMock()
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    get library() {
      return mockLibrary;
    },
    open: (...args: unknown[]) => openMock(...args)
  }
}));

import { recoverDownloadAuth } from '#lib/download-auth-recovery.ts';

beforeEach(() => {
  gotoMock.mockReset();
  toastFn.mockReset();
  toastError.mockReset();
  fetchCurrentUserMock.mockReset();
  openMock.mockReset();
  mockLibrary = { songs: new Map(), collections: [], bytes: 0, waitsForWifi: false };
});

describe('recoverDownloadAuth', () => {
  it('forces Downloads.open and shows a Wi-Fi toast when the web session is active', async () => {
    fetchCurrentUserMock.mockResolvedValue({
      id: 'user-1',
      email: 'a@example.com',
      role: 'Admin',
      displayName: null
    });
    openMock.mockResolvedValue(undefined);

    const result = await recoverDownloadAuth();

    expect(result).toBe('resumed');
    expect(openMock).toHaveBeenCalledWith('user-1', { force: true });
    expect(gotoMock).not.toHaveBeenCalled();
    expect(toastFn).toHaveBeenCalledWith('Resuming downloads', {
      description: 'Downloads run over Wi-Fi only.'
    });
    expect(toastError).not.toHaveBeenCalled();
  });

  it('shows a queued Wi-Fi-waiting toast when waitsForWifi is true after forced open', async () => {
    fetchCurrentUserMock.mockResolvedValue({
      id: 'user-1',
      email: 'a@example.com',
      role: 'Admin',
      displayName: null
    });
    openMock.mockImplementation(() => {
      mockLibrary = { ...mockLibrary, waitsForWifi: true };
      return Promise.resolve();
    });

    const result = await recoverDownloadAuth();

    expect(result).toBe('resumed');
    expect(openMock).toHaveBeenCalledWith('user-1', { force: true });
    expect(toastFn).toHaveBeenCalledWith('Queued downloads to resume', {
      description: 'Waiting for Wi-Fi to download.'
    });
  });

  it('routes to /login?reauth=1 when /api/auth/me returns 401 (null)', async () => {
    fetchCurrentUserMock.mockResolvedValue(null);
    gotoMock.mockResolvedValue(undefined);

    const result = await recoverDownloadAuth();

    expect(result).toBe('login');
    expect(gotoMock).toHaveBeenCalledWith('/login?reauth=1');
    expect(openMock).not.toHaveBeenCalled();
    expect(toastFn).not.toHaveBeenCalled();
    expect(toastError).not.toHaveBeenCalled();
  });

  it('shows a plain-language error toast when the session probe fails', async () => {
    fetchCurrentUserMock.mockRejectedValue(new Error('502 Bad Gateway'));

    const result = await recoverDownloadAuth();

    expect(result).toBe('error');
    expect(openMock).not.toHaveBeenCalled();
    expect(gotoMock).not.toHaveBeenCalled();
    expect(toastFn).not.toHaveBeenCalled();
    expect(toastError).toHaveBeenCalledWith('Couldn’t resume your downloads');
  });

  it('shows a plain-language error toast when forced Downloads.open rejects', async () => {
    fetchCurrentUserMock.mockResolvedValue({
      id: 'user-1',
      email: 'a@example.com',
      role: 'Admin',
      displayName: null
    });
    openMock.mockRejectedValue(new Error('bridge unavailable'));

    const result = await recoverDownloadAuth();

    expect(result).toBe('error');
    expect(toastFn).not.toHaveBeenCalled();
    expect(toastError).toHaveBeenCalledWith('Couldn’t resume your downloads');
  });
});

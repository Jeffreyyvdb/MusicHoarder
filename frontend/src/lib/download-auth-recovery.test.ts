import { beforeEach, describe, expect, it, vi } from 'vitest';

const gotoMock = vi.fn();
const toastFn = vi.fn();
const toastError = vi.fn();
const fetchCurrentUserMock = vi.fn();
const openMock = vi.fn();

vi.mock('$app/navigation', () => ({ goto: (...args: unknown[]) => gotoMock(...args) }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign((...args: unknown[]) => toastFn(...args), {
    error: (...args: unknown[]) => toastError(...args)
  })
}));
vi.mock('#lib/api/auth.ts', () => ({
  fetchCurrentUser: () => fetchCurrentUserMock()
}));
vi.mock('#lib/stores/downloads.svelte.ts', () => ({
  downloadsStore: {
    library: { waitsForWifi: false },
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
});

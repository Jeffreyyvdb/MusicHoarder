import { afterEach, describe, expect, it, vi } from 'vitest';
import { exportMyData } from '#lib/data-export.ts';

const inApp = () =>
  vi.stubGlobal('window', {
    Capacitor: { isNativePlatform: () => true, getPlatform: () => 'ios' }
  });

afterEach(() => vi.unstubAllGlobals());

describe('exportMyData', () => {
  it('lets a browser save the file as it arrives', async () => {
    const link = { href: '', download: 'unset', click: vi.fn() };
    const fetcher = vi.fn();
    vi.stubGlobal('document', { createElement: () => link });
    vi.stubGlobal('fetch', fetcher);

    expect(await exportMyData()).toEqual({ kind: 'saved' });

    expect(link).toMatchObject({ href: '/api/mh/api/auth/export', download: '' });
    expect(link.click).toHaveBeenCalledOnce();
    expect(fetcher).not.toHaveBeenCalled();
  });

  it('hands the app a file for the share sheet, and closing the sheet is no failure', async () => {
    inApp();
    const share = vi.fn().mockRejectedValue(new DOMException('closed', 'AbortError'));
    vi.stubGlobal('navigator', { share, canShare: () => true });
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{"account":1}')));

    const result = await exportMyData();
    if (result.kind !== 'ready') throw new Error('no file');
    expect(share).not.toHaveBeenCalled();
    await result.share();

    const [{ files }] = share.mock.calls[0] as [{ files: File[] }];
    expect(files[0].name).toMatch(/^musichoarder-\d{4}-\d\d-\d\d\.json$/);
    expect(await files[0].text()).toBe('{"account":1}');
  });

  it('says so when the app cannot share a file, or the server refuses', async () => {
    inApp();
    vi.stubGlobal('navigator', {});
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}')));
    await expect(exportMyData()).rejects.toThrow('browser');

    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}', { status: 403 })));
    await expect(exportMyData()).rejects.toThrow();
  });
});

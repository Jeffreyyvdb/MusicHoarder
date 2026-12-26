import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '#lib/api/core.ts';
import { exportMyData, parseContentDispositionFilename } from '#lib/data-export.ts';

const inApp = () =>
  vi.stubGlobal('window', {
    Capacitor: { isNativePlatform: () => true, getPlatform: () => 'ios' }
  });

function stubBrowserDownload() {
  const link = { href: '', download: '', click: vi.fn() };
  const createObjectURL = vi.fn(() => 'blob:mock-export-url');
  const revokeObjectURL = vi.fn();
  vi.stubGlobal('document', { createElement: vi.fn(() => link) });
  vi.stubGlobal('URL', { createObjectURL, revokeObjectURL });
  return { link, createObjectURL, revokeObjectURL };
}

afterEach(() => vi.unstubAllGlobals());

describe('parseContentDispositionFilename', () => {
  it('extracts quoted, unquoted, and RFC 5987 filenames safely', () => {
    expect(
      parseContentDispositionFilename('attachment; filename="musichoarder-2026-12-25.json"')
    ).toBe('musichoarder-2026-12-25.json');
    expect(parseContentDispositionFilename('attachment; filename=export.json')).toBe('export.json');
    expect(
      parseContentDispositionFilename(
        "attachment; filename*=UTF-8''musichoarder-2026-12-25%20copy.json"
      )
    ).toBe('musichoarder-2026-12-25 copy.json');
    expect(parseContentDispositionFilename('attachment; filename="../../secret.json"')).toBe(
      'secret.json'
    );
    expect(parseContentDispositionFilename('attachment')).toBeNull();
    expect(parseContentDispositionFilename(null)).toBeNull();
  });
});

describe('exportMyData', () => {
  it('fetches with no-store on web, uses Content-Disposition filename, downloads via object URL, and revokes it', async () => {
    const { link, createObjectURL, revokeObjectURL } = stubBrowserDownload();
    const fetcher = vi.fn().mockResolvedValue(
      new Response('{"account":1}', {
        status: 200,
        headers: {
          'content-type': 'application/json',
          'content-disposition': 'attachment; filename="musichoarder-2026-12-25.json"'
        }
      })
    );
    vi.stubGlobal('fetch', fetcher);

    const result = await exportMyData();

    expect(result).toEqual({ kind: 'saved', filename: 'musichoarder-2026-12-25.json' });
    expect(fetcher).toHaveBeenCalledWith('/api/mh/api/auth/export', { cache: 'no-store' });
    expect(createObjectURL).toHaveBeenCalledOnce();
    const [blob] = createObjectURL.mock.calls[0] as unknown as [Blob];
    expect(await blob.text()).toBe('{"account":1}');
    expect(link).toMatchObject({
      href: 'blob:mock-export-url',
      download: 'musichoarder-2026-12-25.json'
    });
    expect(link.click).toHaveBeenCalledOnce();
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:mock-export-url');
  });

  it('falls back to musichoarder-YYYY-MM-DD.json when Content-Disposition is missing', async () => {
    const { link, revokeObjectURL } = stubBrowserDownload();
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{"account":1}')));

    const result = await exportMyData();

    expect(result.kind).toBe('saved');
    expect(result.filename).toMatch(/^musichoarder-\d{4}-\d\d-\d\d\.json$/);
    expect(link.download).toBe(result.filename);
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:mock-export-url');
  });

  it('revokes the object URL even if clicking the download link throws', async () => {
    const { link, revokeObjectURL } = stubBrowserDownload();
    link.click.mockImplementation(() => {
      throw new Error('click blocked');
    });
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('{}')));

    await expect(exportMyData()).rejects.toThrow('click blocked');
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:mock-export-url');
  });

  it.each([
    { status: 401, body: '{"error":"unauthenticated"}', expected: 'Please sign in to continue.' },
    {
      status: 403,
      body: '{"error":"user_unavailable","message":"Account unavailable."}',
      expected: 'Account unavailable.'
    },
    {
      status: 500,
      body: '{"message":"Export failed on the server."}',
      expected: 'Export failed on the server.'
    },
    {
      status: 503,
      body: '',
      expected: 'The server is temporarily unavailable. Try again in a moment.'
    }
  ])(
    'throws ApiError on web HTTP $status without downloading an error document',
    async ({ status, body, expected }) => {
      const { link, createObjectURL, revokeObjectURL } = stubBrowserDownload();
      vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(body, { status })));

      await expect(exportMyData()).rejects.toSatisfy(
        (err: unknown) =>
          err instanceof ApiError && err.status === status && err.message === expected
      );
      expect(createObjectURL).not.toHaveBeenCalled();
      expect(link.click).not.toHaveBeenCalled();
      expect(revokeObjectURL).not.toHaveBeenCalled();
    }
  );

  it('returns shared on native share completion and cancelled on AbortError, rethrowing other errors', async () => {
    inApp();
    const share = vi
      .fn()
      .mockResolvedValueOnce(undefined)
      .mockRejectedValueOnce(new DOMException('closed', 'AbortError'))
      .mockRejectedValueOnce(new Error('Share sheet failed'));
    vi.stubGlobal('navigator', { share, canShare: () => true });
    vi.stubGlobal(
      'fetch',
      vi.fn().mockResolvedValue(
        new Response('{"account":1}', {
          headers: {
            'content-disposition': 'attachment; filename="musichoarder-2026-12-25.json"'
          }
        })
      )
    );

    const result = await exportMyData();
    if (result.kind !== 'ready') throw new Error('expected ready export');
    expect(result.filename).toBe('musichoarder-2026-12-25.json');
    expect(share).not.toHaveBeenCalled();

    expect(await result.share()).toBe('shared');
    expect(await result.share()).toBe('cancelled');
    await expect(result.share()).rejects.toThrow('Share sheet failed');

    const [{ files }] = share.mock.calls[0] as [{ files: File[] }];
    expect(files[0].name).toBe('musichoarder-2026-12-25.json');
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

import { afterEach, describe, expect, it, vi } from 'vitest';
import { previewPlaylistImport } from '#lib/api-client.ts';

afterEach(() => {
  vi.restoreAllMocks();
});

describe('previewPlaylistImport AbortSignal forwarding', () => {
  it('forwards the AbortSignal to fetch when previewing an M3U playlist', async () => {
    const controller = new AbortController();
    const responseBody = {
      suggestedName: 'Late Night Synthwave',
      fileName: 'synthwave.m3u8',
      totalEntries: 2,
      duplicateCount: 0,
      skippedCount: 0,
      playlists: [],
      matched: [],
      matchedCount: 0,
      unmatched: [],
      unmatchedCount: 0,
      canRequest: false,
      requestCount: 0,
      alreadyRequestedCount: 0,
      leftOutCount: 0
    };

    const fetchSpy = vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(JSON.stringify(responseBody), {
        status: 200,
        headers: { 'content-type': 'application/json' }
      })
    );

    const file = new File(['#EXTM3U\n/track1.flac\n'], 'synthwave.m3u8', {
      type: 'audio/x-mpegurl'
    });

    const result = await previewPlaylistImport(file, controller.signal);

    expect(result).toEqual(responseBody);
    expect(fetchSpy).toHaveBeenCalledTimes(1);
    const [url, init] = fetchSpy.mock.calls[0];
    expect(String(url)).toContain('/api/playlists/import/preview');
    expect(init?.method).toBe('POST');
    expect(init?.signal).toBe(controller.signal);
    expect(init?.body).toBeInstanceOf(FormData);
  });

  it('rejects when the caller aborts the signal before fetch settles', async () => {
    const controller = new AbortController();

    vi.spyOn(globalThis, 'fetch').mockImplementationOnce(
      (_input, init) =>
        new Promise((_resolve, reject) => {
          init?.signal?.addEventListener('abort', () => {
            reject(new DOMException('The operation was aborted.', 'AbortError'));
          });
        })
    );

    const file = new File(['#EXTM3U\n/track1.flac\n'], 'slow.m3u8', {
      type: 'audio/x-mpegurl'
    });

    const pending = previewPlaylistImport(file, controller.signal);
    controller.abort();

    await expect(pending).rejects.toMatchObject({ name: 'AbortError' });
  });
});

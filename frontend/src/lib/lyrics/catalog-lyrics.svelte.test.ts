import { beforeEach, describe, expect, it, vi } from 'vitest';

const api = vi.hoisted(() => ({ fetchCatalogLyrics: vi.fn() }));
vi.mock('#lib/api-client.ts', () => api);

const { createCatalogLyrics } = await import('#lib/lyrics/catalog-lyrics.svelte.ts');

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(() => api.fetchCatalogLyrics.mockReset());

describe('the lyrics of a song that streams from the catalog', () => {
  it('shows the words once they are in, and asks once per song', async () => {
    api.fetchCatalogLyrics.mockResolvedValue({ synced: '[00:01.00]Work it', plain: 'Work it' });
    const lyrics = createCatalogLyrics(() => '101');

    lyrics.sync();
    lyrics.sync();
    expect(lyrics.doc.loadState).toBe('loading');
    await settle();

    expect(api.fetchCatalogLyrics).toHaveBeenCalledOnce();
    expect(lyrics.doc.synced).toBe('[00:01.00]Work it');
    expect(lyrics.none).toBe(false);
  });

  it('drops the answer for a song that is no longer on', async () => {
    let id = '101';
    let answerFirst: (words: object) => void = () => {};
    api.fetchCatalogLyrics
      .mockReturnValueOnce(new Promise((resolve) => (answerFirst = resolve)))
      .mockResolvedValueOnce({ plain: 'second' });
    const lyrics = createCatalogLyrics(() => id);
    lyrics.sync();
    id = '102';
    lyrics.sync();
    await settle();

    answerFirst({ plain: 'first' });
    await settle();

    expect(lyrics.doc.plain).toBe('second');
  });

  it('tells a song without lyrics from one whose lookup failed, which can be tried again', async () => {
    api.fetchCatalogLyrics.mockRejectedValueOnce(new Error('down')).mockResolvedValueOnce({});
    const lyrics = createCatalogLyrics(() => '101');
    lyrics.sync();
    await settle();
    expect(lyrics.doc.loadState).toBe('error');
    expect(lyrics.none).toBe(false);

    lyrics.doc.retry();
    await settle();
    expect(lyrics.none).toBe(true);
  });
});

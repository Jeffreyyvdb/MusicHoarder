import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { CatalogTrack } from '#lib/api-client.ts';

// The real api-client, so the toast is checked against what the server's refusal turns into.
const toasts = vi.hoisted(() => ({ plain: vi.fn(), success: vi.fn(), error: vi.fn() }));
vi.mock('svelte-sonner', () => ({
  toast: Object.assign(toasts.plain, { success: toasts.success, error: toasts.error })
}));

const track: CatalogTrack = {
  deezerId: '3135556',
  title: 'Harder, Better, Faster, Stronger',
  artist: 'Daft Punk',
  album: 'Discovery',
  durationMs: 224_000,
  coverUrl: null,
  explicit: false,
  hasPreview: true,
  wishlistStatus: null
};

let adds: typeof import('#lib/catalog-adds.svelte.ts').catalogAdds;

beforeEach(async () => {
  vi.resetModules();
  toasts.plain.mockReset();
  toasts.success.mockReset();
  toasts.error.mockReset();
  ({ catalogAdds: adds } = await import('#lib/catalog-adds.svelte.ts'));
});

afterEach(() => vi.unstubAllGlobals());

function refuse(errorCode: string, detail: string) {
  const body = { type: 'about:blank', title: 'Refused', status: 409, detail, errorCode };
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify(body), { status: 409 }))
  );
}

describe('an add the server refuses', () => {
  it.each([
    [
      'request_quota_exceeded',
      'You have 50 requests waiting to download, the most this server allows. Add more once some of them have finished.'
    ],
    [
      'requests_need_hosted_storage',
      'This server keeps one shared music folder, so it cannot download music into your own library. Ask its administrator to add what you are looking for.'
    ]
  ])('says why in a toast (%s) and leaves the track addable', async (errorCode, detail) => {
    refuse(errorCode, detail);

    await adds.add(track);

    expect(toasts.error).toHaveBeenCalledExactlyOnceWith(detail);
    expect(toasts.success).not.toHaveBeenCalled();
    expect(adds.canAdd(track)).toBe(true);
    expect(adds.labelOf(track)).toBeNull();
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, saveInstanceSettings } from '#lib/api-client.ts';

const json = (status: number, body: unknown) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });

describe('saveInstanceSettings', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('PUTs the values under `values` and returns the new settings', async () => {
    const fetchMock = vi.fn(async () => json(200, { settings: [], problems: [] }));
    vi.stubGlobal('fetch', fetchMock);

    const result = await saveInstanceSettings({
      'QualityGrading:Model': 'm',
      'Resend:ApiKey': null
    });

    expect(result).toEqual({ ok: true, settings: { settings: [], problems: [] } });
    const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit];
    expect(url).toMatch(/\/api\/settings\/instance$/);
    expect(init.method).toBe('PUT');
    expect(JSON.parse(init.body as string)).toEqual({
      values: { 'QualityGrading:Model': 'm', 'Resend:ApiKey': null }
    });
  });

  it('returns a refusal with its per-field errors instead of throwing', async () => {
    const errors = [{ key: 'Navidrome:BaseUrl', message: 'Must be an absolute http(s) URL.' }];
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => json(400, { message: 'Some values are not valid.', errors }))
    );

    await expect(saveInstanceSettings({ 'Navidrome:BaseUrl': 'nope' })).resolves.toEqual({
      ok: false,
      message: 'Some values are not valid.',
      errors
    });
  });

  it('throws an ApiError for anything else', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => json(403, { error: 'admin_required' }))
    );

    await expect(saveInstanceSettings({})).rejects.toBeInstanceOf(ApiError);
  });
});

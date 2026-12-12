import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { EnrichmentDetail, QualitySongRow, SongQualityGradeView } from '#lib/api-client.ts';
import { createQualityDetailLoader } from './quality-detail-loader.svelte.ts';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));
vi.mock('$app/env/public', () => ({ PUBLIC_LOOPING_URL: '' }));
vi.mock('$app/navigation', () => ({ goto: vi.fn() }));
vi.mock('$app/state', () => ({
  page: {
    url: new URL('http://localhost/quality'),
    data: {
      user: {
        id: 'u1',
        email: 'admin@example.com',
        role: 'Admin',
        isAdmin: true,
        capabilities: []
      }
    }
  }
}));

const { default: QualityDetail } = await import('./QualityDetail.svelte');

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason?: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

function makeRow(songId: number, overrides: Partial<QualitySongRow> = {}): QualitySongRow {
  return {
    songId,
    fileName: `track-${songId}.flac`,
    sourcePath: `/inbox/track-${songId}.flac`,
    artist: `Artist ${songId}`,
    title: `Track ${songId}`,
    album: `Album ${songId}`,
    score: 42,
    verdict: 'Wrong',
    summary: 'Album mismatch detected',
    issues: [{ code: 'wrong_album', severity: 'high', detail: 'Matched compilation instead' }],
    enrichmentStatusAtGrade: 'Matched',
    destinationPathPreview: `/library/Artist ${songId}/Album ${songId}/01 - Track ${songId}.flac`,
    gradedAtUtc: '2026-12-10T12:00:00Z',
    bucket: 'silent',
    ...overrides
  };
}

function makeDetail(songId: number): EnrichmentDetail {
  return {
    id: songId,
    fileName: `track-${songId}.flac`,
    sourcePath: `/inbox/track-${songId}.flac`,
    destinationPath: `/library/Artist ${songId}/Album ${songId}/01 - Track ${songId}.flac`,
    enrichmentStatus: 'Matched',
    matchConfidence: 0.94,
    originalMetadataCaptured: true,
    source: {
      title: `Track ${songId}`,
      artist: `Artist ${songId}`,
      album: `Album ${songId}`
    },
    current: {
      title: `Track ${songId}`,
      artist: `Artist ${songId}`,
      albumArtist: `Artist ${songId}`,
      album: `Album ${songId}`,
      year: 2024,
      trackNumber: 1
    },
    diff: [],
    providerAttempts: [],
    changeLog: []
  };
}

function makeGrade(
  songId: number,
  overrides: Partial<SongQualityGradeView> = {}
): SongQualityGradeView {
  return {
    songId,
    graded: true,
    score: 88,
    verdict: 'Good',
    summary: 'Updated AI grader verdict',
    issues: [],
    model: 'gpt-5-mini',
    promptVersion: 3,
    enrichmentStatusAtGrade: 'Matched',
    destinationPathPreview: `/library/Artist ${songId}/Updated/01 - Track ${songId}.flac`,
    durationMs: 410,
    gradedAtUtc: '2026-12-11T00:00:00Z',
    ...overrides
  };
}

describe('QualityDetail component rendering', () => {
  it('renders LoadErrorState with Retry instead of the spinner on dossier failure while preserving header, verdict, reasoning, and write path', async () => {
    const row = makeRow(77);
    const loader = createQualityDetailLoader({
      fetchEnrichmentDetail: vi.fn().mockRejectedValue(new Error('503 Service Unavailable')),
      fetchSongQualityGrade: vi
        .fn()
        .mockResolvedValue(makeGrade(77, { score: 91, verdict: 'Good' }))
    });

    await loader.retry(77);

    const { body } = render(QualityDetail, {
      props: { row, layout: 'pane', loader }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain("Couldn't load provenance dossier");
    expect(body).toContain('503 Service Unavailable');
    expect(body).toContain('Retry');
    expect(body).not.toContain('Loading provenance dossier');

    // Header, updated grade verdict, reasoning, and write path stay visible.
    expect(body).toContain('Track 77');
    expect(body).toContain('91/100');
    expect(body).toContain('Updated AI grader verdict');
    expect(body).toContain('/library/Artist 77/Updated/01 - Track 77.flac');
  });

  it('disables the Retry button while a dossier retry is in flight', async () => {
    const row = makeRow(88);
    const pendingRetry = deferred<EnrichmentDetail>();
    let attempt = 0;

    const loader = createQualityDetailLoader({
      fetchEnrichmentDetail: vi.fn().mockImplementation(() => {
        attempt += 1;
        return attempt === 1 ? Promise.reject(new Error('Temporary outage')) : pendingRetry.promise;
      }),
      fetchSongQualityGrade: vi.fn().mockResolvedValue(makeGrade(88))
    });

    await loader.retry(88);
    const inFlight = loader.retry(88);

    const { body } = render(QualityDetail, {
      props: { row, layout: 'pane', loader }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('Temporary outage');
    expect(body).toMatch(/<button[^>]*disabled[^>]*>[\s\S]*?Retry[\s\S]*?<\/button>/);

    pendingRetry.resolve(makeDetail(88));
    await inFlight;
  });

  it('labels the /track/{songId} link as "View timeline" with the History icon in both pane and page layouts', () => {
    const row = makeRow(55);
    const loader = createQualityDetailLoader({
      fetchEnrichmentDetail: vi.fn().mockResolvedValue(makeDetail(55)),
      fetchSongQualityGrade: vi.fn().mockResolvedValue(makeGrade(55))
    });

    const paneHtml = render(QualityDetail, {
      props: { row, layout: 'pane', loader }
    }).body;

    expect(paneHtml).toContain('href="/track/55"');
    expect(paneHtml).toContain('View timeline');
    expect(paneHtml).not.toContain('Open in review');

    // DropdownMenu.Item in the `page` layout is closed during SSR, so also verify its source markup.
    const source = readFileSync(join(import.meta.dirname, 'QualityDetail.svelte'), 'utf8');
    expect(source).not.toContain('Open in review');
    expect(source).not.toContain('reviewHref');
    expect(source).not.toContain('ExternalLink');
    expect(source).toContain("const timelineHref = $derived(row ? `/track/${row.songId}` : '#');");
    expect(source).toMatch(
      /<DropdownMenu\.Item onSelect=\{\(\) => void goto\(timelineHref\)\}>[\s\S]*?<History[\s\S]*?View timeline/
    );
    expect(source).toMatch(/href=\{timelineHref\}[\s\S]*?<History[\s\S]*?View timeline/);
  });

  it('renders h2 track title and h3 Provenance dossier in desktop pane layout', async () => {
    const row = makeRow(91);
    const loader = createQualityDetailLoader({
      fetchEnrichmentDetail: vi.fn().mockResolvedValue(makeDetail(91)),
      fetchSongQualityGrade: vi.fn().mockResolvedValue(makeGrade(91))
    });

    await loader.retry(91);

    const { body } = render(QualityDetail, {
      props: { row, layout: 'pane', loader }
    });

    expect(body).not.toContain('<h1');
    expect(body.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/)?.[0] ?? '').toContain('Track 91');
    expect(body.match(/<h3\b[^>]*>[\s\S]*?<\/h3>/)?.[0] ?? '').toContain('Provenance dossier');
  });

  it('renders h1 toolbar, div hero title, and h2 Provenance dossier in mobile page layout', async () => {
    const row = makeRow(92);
    const loader = createQualityDetailLoader({
      fetchEnrichmentDetail: vi.fn().mockResolvedValue(makeDetail(92)),
      fetchSongQualityGrade: vi.fn().mockResolvedValue(makeGrade(92))
    });

    await loader.retry(92);

    const { body } = render(QualityDetail, {
      props: { row, layout: 'page', loader }
    });

    expect(body.match(/<h1\b[^>]*>[\s\S]*?<\/h1>/)?.[0] ?? '').toContain('Track 92');
    const h2 = body.match(/<h2\b[^>]*>[\s\S]*?<\/h2>/)?.[0] ?? '';
    expect(h2).toContain('Provenance dossier');
    expect(h2).not.toContain('Track 92');
    expect(body).not.toContain('<h3');
  });
});

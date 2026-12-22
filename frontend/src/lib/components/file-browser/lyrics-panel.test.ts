import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import { ApiError } from '#lib/api-client.ts';
import { createLyricsDoc, type LyricsDocApi } from '#lib/lyrics/lyrics-doc.svelte.ts';
import { mediaFocusRingInsetClass } from '#lib/utils.ts';

const mockPageState = {
  url: new URL('http://localhost/'),
  data: { user: null as { isAdmin: boolean } | null }
};

vi.mock('$app/state', () => ({
  page: mockPageState
}));

const { default: LyricsPanel } = await import('./LyricsPanel.svelte');

const SAMPLE_PLAIN_LYRICS = 'First line of lyrics\nSecond line of lyrics\nThird line of lyrics';
const SAMPLE_SYNCED_LYRICS =
  '[00:05.00]First synced line\n[00:10.00]Second synced line\n[00:15.00]Third synced line';

const FOCUS_RING_TOKENS = mediaFocusRingInsetClass.split(/\s+/).filter(Boolean);

function createSyncedDoc(opts: { songId: number; synced?: string; plain?: string }) {
  const doc = createLyricsDoc({
    songId: () => opts.songId,
    synced: () => opts.synced,
    plain: () => opts.plain,
    hasSynced: () => Boolean(opts.synced),
    hasPlain: () => Boolean(opts.plain),
    status: () => 'Fetched',
    fetchable: false
  });
  doc.syncToSong();
  return doc;
}

function getLyricsRegionTag(body: string): string {
  const match = body.match(/<div\b[^>]*role="region"[^>]*>/);
  expect(match).not.toBeNull();
  return match![0];
}

function expectFocusableLyricsRegion(body: string, variant: 'panel' | 'theater'): void {
  const regionTag = getLyricsRegionTag(body);
  expect(regionTag).toContain('tabindex="0"');
  expect(regionTag).toContain('role="region"');
  expect(regionTag).toContain('aria-label="Lyrics"');
  expect(regionTag).toContain(`data-lyrics-variant="${variant}"`);
  expect(regionTag).toContain('overflow-y-auto');
  for (const token of FOCUS_RING_TOKENS) {
    expect(regionTag).toContain(token);
  }
}

describe('LyricsPanel', () => {
  it.each(['panel', 'theater'] as const)(
    'makes the scroll region focusable with inset focus styling for plain lyrics (%s variant)',
    (variant) => {
      const doc = createSyncedDoc({ songId: 1, plain: SAMPLE_PLAIN_LYRICS });
      const { body } = render(LyricsPanel, {
        props: {
          songId: 1,
          doc,
          variant
        }
      });

      expectFocusableLyricsRegion(body, variant);
      expect(body).toContain('First line of lyrics');
      expect(body).not.toContain('role="button"');
    }
  );

  it.each(['panel', 'theater'] as const)(
    'makes the scroll region focusable with inset focus styling for non-seekable synced lyrics (%s variant)',
    (variant) => {
      const doc = createSyncedDoc({ songId: 2, synced: SAMPLE_SYNCED_LYRICS });
      const { body } = render(LyricsPanel, {
        props: {
          songId: 2,
          doc,
          onSeek: undefined,
          variant
        }
      });

      expectFocusableLyricsRegion(body, variant);
      expect(body).toContain('First synced line');
      expect(body).not.toContain('role="button"');
    }
  );

  it.each(['panel', 'theater'] as const)(
    'keeps both the scroll region and seekable synced lines focusable (%s variant)',
    (variant) => {
      const doc = createSyncedDoc({ songId: 3, synced: SAMPLE_SYNCED_LYRICS });
      const { body } = render(LyricsPanel, {
        props: {
          songId: 3,
          doc,
          onSeek: () => {},
          variant
        }
      });

      expectFocusableLyricsRegion(body, variant);
      const firstLineMatch = body.match(/<div\b[^>]*data-lyric-line="0"[^>]*>/);
      expect(firstLineMatch).not.toBeNull();
      expect(firstLineMatch![0]).toContain('role="button"');
      expect(firstLineMatch![0]).toContain('tabindex="0"');
    }
  );

  it("shows a partial LRC's unheard lines between their neighbours, without a time or a seek", () => {
    const doc = createSyncedDoc({
      songId: 4,
      synced: '[mh:untimed-lines]\n[00:05.00]Heard line\nUnheard line\n[00:15.00]Heard later'
    });
    const { body } = render(LyricsPanel, {
      props: { songId: 4, doc, onSeek: () => {}, variant: 'panel' }
    });

    const line = (i: number) =>
      body.match(new RegExp(`<div\\b[^>]*data-lyric-line="${i}"[^>]*>`))?.[0];
    expect(body.indexOf('Heard line')).toBeLessThan(body.indexOf('Unheard line'));
    expect(body.indexOf('Unheard line')).toBeLessThan(body.indexOf('Heard later'));
    expect(line(0)).toContain('role="button"');
    expect(line(1)).toContain('data-lyric-untimed');
    expect(line(1)).not.toContain('role="button"');
    expect(line(1)).not.toContain('tabindex');
    expect(line(2)).toContain('role="button"');
    expect(body).not.toContain('mh:untimed-lines');
  });

  it('renders an inline destructive error and Try again label on retryable recheck failure', async () => {
    mockPageState.data.user = { isAdmin: true };
    try {
      const doc = createLyricsDoc({
        songId: () => 5,
        synced: () => undefined,
        plain: () => undefined,
        hasSynced: () => false,
        hasPlain: () => false,
        status: () => 'NotFound',
        fetchable: false,
        api: {
          fetchTrackLyrics: vi.fn(),
          verifyLyricsTiming: vi.fn(),
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError('Server error', null, 500);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      });
      doc.syncToSong();
      await doc.recheck();

      const { body } = render(LyricsPanel, {
        props: { songId: 5, doc, variant: 'theater' }
      });
      expect(body).toContain('text-destructive-text');
      expect(body).toContain('Could not search for lyrics right now.');
      expect(body).toContain('Try again');
      expect(body).not.toContain('No lyrics were added or updated.');
    } finally {
      mockPageState.data.user = null;
    }
  });

  it('renders the server reason without Try again label on non-retryable 422 recheck failure', async () => {
    mockPageState.data.user = { isAdmin: true };
    try {
      const reason = 'Track is marked instrumental — LRCLIB has nothing to add.';
      const doc = createLyricsDoc({
        songId: () => 6,
        synced: () => undefined,
        plain: () => SAMPLE_PLAIN_LYRICS,
        hasSynced: () => false,
        hasPlain: () => true,
        status: () => 'Fetched',
        fetchable: false,
        api: {
          fetchTrackLyrics: vi.fn(),
          verifyLyricsTiming: vi.fn(),
          recheckSongLyrics: vi.fn(async () => {
            throw new ApiError(reason, null, 422);
          }) as LyricsDocApi['recheckSongLyrics']
        }
      });
      doc.syncToSong();
      await doc.recheck();

      const { body } = render(LyricsPanel, {
        props: { songId: 6, doc, variant: 'theater' }
      });
      expect(body).toContain('text-destructive-text');
      expect(body).toContain(reason);
      expect(body).toContain('Look for synced lyrics');
      expect(body).not.toContain('Try again');
      expect(body).not.toContain('No lyrics were added or updated.');
    } finally {
      mockPageState.data.user = null;
    }
  });
});

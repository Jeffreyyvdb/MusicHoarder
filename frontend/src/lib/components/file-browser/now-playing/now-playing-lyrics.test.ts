import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';
import type { ApiSong } from '#lib/api-client.ts';
import type { AiLyrics } from '#lib/lyrics/ai-lyrics.svelte.ts';
import type { LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
import NowPlayingLyrics from './NowPlayingLyrics.svelte';

vi.mock('$app/env', () => ({ browser: false }));
vi.mock('$app/state', () => ({ page: { url: new URL('http://localhost/'), data: {} } }));

function makeSong(): ApiSong {
  return {
    id: 1,
    fileName: 'track-1.flac',
    title: 'Track 1',
    artist: 'Artist',
    album: 'Album',
    hasSyncedLyrics: true,
    syncedLyrics: '[00:01.00] la',
    lyricsStatus: 'Fetched'
  } as ApiSong;
}

function makeDoc(): LyricsDoc {
  return {
    synced: '[00:01.00] la',
    plain: undefined,
    status: 'Fetched',
    hasSynced: true,
    hasPlain: false,
    hasAny: true,
    loading: false,
    failed: false,
    sourceLabel: 'LRCLIB',
    provenance: 'Human',
    syncStatus: null,
    syncIssue: null,
    verifyState: 'idle',
    verifyMessage: null,
    recheckState: 'idle',
    retry: vi.fn(),
    verifyTiming: vi.fn(),
    recheck: vi.fn()
  } as unknown as LyricsDoc;
}

function makeAi(overrides: Partial<AiLyrics>): AiLyrics {
  return {
    enhanceState: 'idle',
    enhanceStep: null,
    enhanceTotalSteps: null,
    enhanceError: null,
    enhanceBusy: false,
    hasTranslation: false,
    translationStale: false,
    comparing: false,
    showAiInViewer: false,
    lyricsView: 'original',
    isInstrumental: false,
    viewerKey: 'lrclib',
    secondarySynced: undefined,
    secondaryPlain: undefined,
    setLyricsView: vi.fn(),
    toggleCompare: vi.fn(),
    ...overrides
  } as unknown as AiLyrics;
}

function renderLyrics(aiOverrides: Partial<AiLyrics>): string {
  const doc = makeDoc();
  const { body } = render(NowPlayingLyrics, {
    props: {
      ai: makeAi(aiOverrides),
      song: makeSong(),
      lrclibDoc: doc,
      aiDoc: doc,
      isOwner: true,
      isCurrentlyLoaded: false,
      wide: true,
      lrclibUrl: undefined
    }
  });
  return body;
}

describe('NowPlayingLyrics dynamic step labels', () => {
  it('shows Step 1 of 2 during a two-step transcription run', () => {
    const body = renderLyrics({
      enhanceState: 'transcribing',
      enhanceStep: 1,
      enhanceTotalSteps: 2,
      enhanceBusy: true
    });
    expect(body).toContain('Step 1 of 2 — listening to the audio to sync the lyrics…');
  });

  it('shows Step 2 of 2 during a two-step translation run', () => {
    const body = renderLyrics({
      enhanceState: 'translating',
      enhanceStep: 2,
      enhanceTotalSteps: 2,
      enhanceBusy: true
    });
    expect(body).toContain('Step 2 of 2 — writing the pronunciation guide and translation…');
  });

  it('omits the Step X of Y prefix during a single-step transcription run', () => {
    const body = renderLyrics({
      enhanceState: 'transcribing',
      enhanceStep: 1,
      enhanceTotalSteps: 1,
      enhanceBusy: true
    });
    expect(body).toContain('Listening to the audio to sync the lyrics…');
    expect(body).not.toContain('Step 1 of');
    expect(body).not.toContain('Step 2 of');
  });

  it('omits the Step X of Y prefix during a single-step translation run', () => {
    const body = renderLyrics({
      enhanceState: 'translating',
      enhanceStep: 1,
      enhanceTotalSteps: 1,
      enhanceBusy: true
    });
    expect(body).toContain('Writing the pronunciation guide and translation…');
    expect(body).not.toContain('Step 1 of');
    expect(body).not.toContain('Step 2 of');
  });
});

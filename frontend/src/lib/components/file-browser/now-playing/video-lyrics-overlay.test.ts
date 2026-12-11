import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { createLyricsDoc, type LyricsDoc } from '#lib/lyrics/lyrics-doc.svelte.ts';
import VideoLyricsOverlay from './VideoLyricsOverlay.svelte';

function makeDoc(
  opts: {
    synced?: string;
    plain?: string;
    load?: 'loading' | 'done' | 'failed';
    retry?: () => void;
  } = {}
): LyricsDoc {
  const doc = createLyricsDoc({
    songId: () => 1,
    synced: () => opts.synced,
    plain: () => opts.plain,
    hasSynced: () => Boolean(opts.synced),
    hasPlain: () => Boolean(opts.plain),
    status: () => 'Fetched',
    fetchable: false,
    source: opts.load
      ? {
          answer: () =>
            opts.synced || opts.plain ? { id: 1, synced: opts.synced, plain: opts.plain } : null,
          load: () => opts.load!,
          retry: opts.retry ?? vi.fn()
        }
      : undefined
  });
  doc.syncToSong();
  return doc;
}

describe('VideoLyricsOverlay', () => {
  it('renders a loading indicator when doc.loadState is loading and never flashes the empty message', () => {
    const doc = makeDoc({ load: 'loading' });
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: 1000 }
    });

    expect(body).toContain('role="status"');
    expect(body).toContain('Loading lyrics…');
    expect(body).not.toContain('No lyrics available for this song.');
    expect(body).not.toContain('pointer-events-auto');
  });

  it('renders a loading indicator when the loading prop is true even if doc.loadState is idle', () => {
    const doc = makeDoc();
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: 1000, loading: true }
    });

    expect(body).toContain('role="status"');
    expect(body).toContain('Loading lyrics…');
    expect(body).not.toContain('No lyrics available for this song.');
  });

  it('renders an error state with an interactive Retry button when doc.loadState is error', () => {
    const doc = makeDoc({ load: 'failed' });
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: 1000 }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('Couldn’t load lyrics.');
    expect(body).toContain('Retry');
    expect(body).toContain('pointer-events-auto');
    expect(body).toContain('border-white/60');
    expect(body).not.toContain('backdrop-blur');
    expect(body).not.toContain('No lyrics available for this song.');
  });

  it('renders an error state when the error prop is true even if doc.loadState is idle', () => {
    const doc = makeDoc();
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: 1000, error: true, onRetry: vi.fn() }
    });

    expect(body).toContain('role="alert"');
    expect(body).toContain('Couldn’t load lyrics.');
    expect(body).toContain('Retry');
    expect(body).toContain('pointer-events-auto');
    expect(body).not.toContain('No lyrics available for this song.');
  });

  it('renders the active synced lyric line and optional secondary line once loaded', () => {
    const doc = makeDoc({
      synced: '[00:01.00] First line\n[00:05.00] Second line'
    });
    const { body } = render(VideoLyricsOverlay, {
      props: {
        doc,
        currentTimeMs: 5500,
        secondarySynced: '[00:01.00] Sub one\n[00:05.00] Sub two'
      }
    });

    expect(body).toContain('Second line');
    expect(body).toContain('Sub two');
    expect(body).toContain('text-white/90');
    expect(body).not.toContain('text-white/80');
    expect(body).not.toContain('Loading lyrics…');
    expect(body).not.toContain('No lyrics available for this song.');
  });

  it('renders plain lyrics inside a scrollable pointer-events-auto region when no synced lyrics exist', () => {
    const doc = makeDoc({ plain: 'Plain verse one\nPlain verse two' });
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: null, secondaryPlain: 'Translation line' }
    });

    expect(body).toContain('data-video-lyrics-scroll');
    expect(body).toContain('pointer-events-auto');
    expect(body).toContain('Plain verse one');
    expect(body).toContain('Translation line');
    expect(body).toContain('text-white/90');
    expect(body).not.toContain('text-white/80');
    expect(body).not.toContain('No lyrics available for this song.');
  });

  it('renders the empty fallback only when not loading, not in error, and no lyrics exist', () => {
    const doc = makeDoc();
    const { body } = render(VideoLyricsOverlay, {
      props: { doc, currentTimeMs: null }
    });

    expect(body).toContain('No lyrics available for this song.');
    expect(body).toContain('text-white/90');
    expect(body).not.toContain('text-white/80');
    expect(body).not.toContain('Loading lyrics…');
    expect(body).not.toContain('Couldn’t load lyrics.');
  });
});

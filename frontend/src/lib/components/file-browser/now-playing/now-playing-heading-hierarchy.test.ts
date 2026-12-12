import { createRawSnippet, type Snippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it, vi } from 'vitest';

vi.mock('$app/env', () => ({ browser: false, dev: false, building: false }));

const { default: NowPlayingLayout } = await import('./NowPlayingLayout.svelte');

const h1TitleBlock = createRawSnippet(() => ({
  render: () => '<div><h1>Midnight Drive</h1><p>The Band</p></div>'
}));

const emptySnippet = createRawSnippet(() => ({
  render: () => '<div></div>'
}));

const queueModeContent = createRawSnippet(() => ({
  render: () => '<div><h2>Album Title</h2><h3>Up next</h3></div>'
}));

function renderLayout(
  overrides: {
    wide?: boolean;
    stage?: 'lyrics' | 'video' | 'queue' | null;
    condensedTitleTag?: 'h1' | 'h2';
    modeContent?: Snippet;
  } = {}
) {
  return render(NowPlayingLayout, {
    props: {
      wide: overrides.wide ?? false,
      stage: overrides.stage ?? null,
      condensedTitleTag: overrides.condensedTitleTag,
      trackTitle: 'Midnight Drive',
      trackArtist: 'The Band',
      albumTitle: 'Nightscapes',
      coverUrl: null,
      isCurrentlyLoaded: false,
      isCurrentlyPlaying: false,
      artPlaying: false,
      onShowArtwork: vi.fn(),
      titleBlock: h1TitleBlock,
      transport: emptySnippet,
      bottomRow: emptySnippet,
      modeContent: overrides.modeContent ?? emptySnippet
    }
  }).body;
}

describe('NowPlayingLayout condensedTitleTag heading hierarchy', () => {
  it('wraps the condensed top-bar button inside h1 when stage is open and condensedTitleTag="h1"', () => {
    for (const stage of ['lyrics', 'video', 'queue'] as const) {
      const body = renderLayout({
        wide: false,
        stage,
        condensedTitleTag: 'h1',
        modeContent: stage === 'queue' ? queueModeContent : emptySnippet
      });

      const h1Matches = body.match(/<h1\b[^>]*>[\s\S]*?<\/h1>/g) ?? [];
      expect(h1Matches).toHaveLength(1);
      expect(h1Matches[0]).toMatch(
        /^<h1[^>]*class="[^"]*flex min-w-0 flex-1[^"]*"[^>]*>[\s\S]*<button\b/
      );
      expect(h1Matches[0]).toContain('Midnight Drive');

      // HTML5 content model: never nest a heading element inside a <button>.
      const buttons = body.match(/<button\b[^>]*>[\s\S]*?<\/button>/g) ?? [];
      expect(buttons.length).toBeGreaterThan(0);
      for (const button of buttons) {
        expect(button).not.toMatch(/<h[1-6]\b/);
      }

      if (stage === 'queue') {
        expect(body).toContain('<h2>Album Title</h2>');
        expect(body).toContain('<h3>Up next</h3>');
      }
    }
  });

  it('keeps a single h1 in artwork mode (stage=null) without duplicating it in topBar', () => {
    const compactBody = renderLayout({
      wide: false,
      stage: null,
      condensedTitleTag: 'h1'
    });
    expect(compactBody.match(/<h1\b/g) ?? []).toHaveLength(1);

    const wideBody = renderLayout({
      wide: true,
      stage: 'queue',
      condensedTitleTag: 'h1',
      modeContent: queueModeContent
    });
    expect(wideBody.match(/<h1\b/g) ?? []).toHaveLength(1);
  });

  it('leaves the condensed top-bar button unwrapped when condensedTitleTag is omitted', () => {
    const body = renderLayout({
      wide: false,
      stage: 'lyrics'
    });

    expect(body).not.toContain('<h1');
    expect(body).not.toContain('<h2');
    expect(body).toContain('aria-label="Midnight Drive by The Band. Show the artwork"');
  });
});

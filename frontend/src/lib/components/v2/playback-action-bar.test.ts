import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { shuffleScopes } from '#lib/shuffle-prefs.ts';

let shuffleEnabled = false;

vi.mock('#lib/stores/player.svelte.ts', () => ({
  playerStore: {
    shuffleFor: () => shuffleEnabled,
    setShuffleFor: vi.fn()
  }
}));

import PlaybackActionBar from '#lib/components/v2/PlaybackActionBar.svelte';

describe('PlaybackActionBar', () => {
  beforeEach(() => {
    shuffleEnabled = false;
  });

  it('renders pill appearance with full-width Play and ShuffleToggle buttons', () => {
    const { body } = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.library
      }
    });

    expect(body).toContain('flex w-full shrink-0 gap-3');
    expect(body).toContain('text-primary flex-1');
    expect(body).toContain('Play');
    expect(body).toContain('Shuffle');
    expect(body).toContain('aria-pressed="false"');
    expect(body).not.toContain('role="status"');
    expect(body).not.toContain('inline-grid');
  });

  it('renders sm appearance with compact rounded-full Play and ShuffleToggle buttons', () => {
    const { body } = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.playlist(7)
      }
    });

    expect(body).toContain('flex shrink-0 gap-2');
    expect(body).toContain('h-8 gap-1.5 rounded-full px-3');
    expect(body).toContain('Play');
    expect(body).toContain('Shuffle');
    expect(body).toContain('aria-pressed="false"');
    expect(body).not.toContain('inline-grid');
  });

  it('omits ShuffleToggle when shuffleScope is null or omitted', () => {
    const withNull = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: null
      }
    }).body;
    expect(withNull).toContain('Play');
    expect(withNull).not.toContain('Shuffle');
    expect(withNull).not.toContain('aria-pressed=');

    const omitted = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn()
      }
    }).body;
    expect(omitted).toContain('Play');
    expect(omitted).not.toContain('Shuffle');
    expect(omitted).not.toContain('aria-pressed=');
  });

  it('disables the Play button when disabled is true in both pill and sm layouts', () => {
    const pill = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.library,
        disabled: true
      }
    }).body;
    expect(pill).toMatch(/<button\b[^>]*\bdisabled\b[^>]*>[\s\S]*?Play[\s\S]*?<\/button>/);

    const sm = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.library,
        disabled: true
      }
    }).body;
    expect(sm).toMatch(/<button\b[^>]*\bdisabled\b[^>]*>[\s\S]*?Play[\s\S]*?<\/button>/);
  });

  it('renders Spinner inside the Play button when loading is true', () => {
    const pill = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('catalog:alb-1'),
        loading: true
      }
    }).body;
    expect(pill).toContain('role="status"');
    expect(pill).toContain('aria-label="Loading"');
    expect(pill).toContain('Play');

    const sm = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('catalog:alb-1'),
        loading: true
      }
    }).body;
    expect(sm).toContain('role="status"');
    expect(sm).toContain('aria-label="Loading"');
    expect(sm).toContain('Play');
  });

  it('toggles Play and Pause in pill layout and uses width-stable StableLabel in sm layout', () => {
    const pillPaused = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('radiohead/in-rainbows'),
        playing: false
      }
    }).body;
    expect(pillPaused).toContain('Play');
    expect(pillPaused).not.toContain('Pause');

    const pillPlaying = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('radiohead/in-rainbows'),
        playing: true
      }
    }).body;
    expect(pillPlaying).toContain('Pause');
    expect(pillPlaying).not.toContain('Play');

    const smPaused = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('radiohead/in-rainbows'),
        playing: false
      }
    }).body;
    expect(smPaused).toContain('inline-grid');
    expect(smPaused).toContain('gap-1.5');
    const smPausedSpans = [
      ...smPaused.matchAll(/<span class="col-start-1[^"]*"[^>]*>[\s\S]*?<\/span>/g)
    ].map((m) => m[0]);
    expect(smPausedSpans).toHaveLength(2);
    expect(smPausedSpans[0]).toContain('Play');
    expect(smPausedSpans[0]).not.toContain('invisible');
    expect(smPausedSpans[1]).toContain('Pause');
    expect(smPausedSpans[1]).toContain('invisible');
    expect(smPausedSpans[1]).toContain('aria-hidden="true"');

    const smPlaying = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('radiohead/in-rainbows'),
        playing: true
      }
    }).body;
    expect(smPlaying).toContain('inline-grid');
    const smPlayingSpans = [
      ...smPlaying.matchAll(/<span class="col-start-1[^"]*"[^>]*>[\s\S]*?<\/span>/g)
    ].map((m) => m[0]);
    expect(smPlayingSpans).toHaveLength(2);
    expect(smPlayingSpans[0]).toContain('Play');
    expect(smPlayingSpans[0]).toContain('invisible');
    expect(smPlayingSpans[0]).toContain('aria-hidden="true"');
    expect(smPlayingSpans[1]).toContain('Pause');
    expect(smPlayingSpans[1]).not.toContain('invisible');
  });

  it('renders trailing snippet content and merges custom container classes', () => {
    const trailing = createRawSnippet(() => ({
      render: () => '<span data-testid="trailing-download">Download</span>'
    }));

    const pill = render(PlaybackActionBar, {
      props: {
        appearance: 'pill',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.library,
        trailing,
        class: 'px-4 pb-1'
      }
    }).body;
    expect(pill).toContain('px-4 pb-1');
    expect(pill).toContain('data-testid="trailing-download"');

    const sm = render(PlaybackActionBar, {
      props: {
        appearance: 'sm',
        onplay: vi.fn(),
        shuffleScope: shuffleScopes.album('radiohead/in-rainbows'),
        trailing,
        class: 'mt-4'
      }
    }).body;
    expect(sm).toContain('mt-4');
    expect(sm).toContain('data-testid="trailing-download"');
  });
});

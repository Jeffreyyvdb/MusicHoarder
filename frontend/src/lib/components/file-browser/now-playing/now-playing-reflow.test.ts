import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';

vi.mock('$app/env', () => ({ browser: false }));

import SongTransport from '#lib/components/file-browser/SongTransport.svelte';

const here = dirname(fileURLToPath(import.meta.url));
const layoutSource = readFileSync(resolve(here, 'NowPlayingLayout.svelte'), 'utf8');

describe('NowPlayingLayout reflow and text-resize layout', () => {
  it('gates the two-column sideways layout on a 560px minimum width', () => {
    expect(layoutSource).toContain(
      "'(orientation: landscape) and (max-height: 500px) and (min-width: 560px)'"
    );
  });

  it('enables vertical scrolling with my-auto and touch-pan-y in compact portrait mode', () => {
    expect(layoutSource).toContain('np-compact-stage');
    expect(layoutSource).toContain('touch-pan-y flex-col overflow-y-auto');
    expect(layoutSource).toContain('np-compact-art-stack mx-auto my-auto');
    expect(layoutSource).not.toContain(
      'flex min-h-0 flex-1 touch-none flex-col justify-center px-8 select-none'
    );
  });

  it('unifies compact body, transport, and bottomRow scrolling below 420px height with px-4 horizontal padding', () => {
    expect(layoutSource).toContain('@media (max-height: 420px)');
    expect(layoutSource).toContain('.np-compact-scroll');
    expect(layoutSource).toContain('touch-action: pan-y;');
    expect(layoutSource).toContain('padding-inline: 1rem;');
  });
});

describe('SongTransport fluid narrow-container sizing', () => {
  it('applies container-query scaling below 300px while preserving 44x44px minimum hit areas and hardware skin hooks', () => {
    const { body } = render(SongTransport, {
      props: {
        isActive: false,
        isPlaying: false,
        fallbackDuration: 245,
        onPlayToggle: vi.fn(),
        onPrevious: vi.fn(),
        onNext: vi.fn(),
        onShuffleToggle: vi.fn(),
        shuffle: true,
        shuffleActive: true,
        format: 'FLAC',
        speedAlways: true,
        media: true
      }
    });

    expect(body).toContain('data-mh-rocker');
    expect(body).toContain('@container');
    expect(body).not.toContain('data-mh-decor="transport-spacer"');
    expect(body).toContain('aria-label="Repeat off"');
    expect(body).toContain('@max-[300px]:size-[44px]');
    expect(body).toContain('@max-[300px]:size-[56px]');
    expect(body).toContain('@max-[300px]:size-[24px]');
    expect(body).toContain('@max-[300px]:size-[28px]');
    expect(body).toContain('@max-[300px]:size-[36px]');
  });

  it('allows the time and capsule row to wrap and grow vertically at 200% text resize', () => {
    const { body } = render(SongTransport, {
      props: {
        isActive: false,
        isPlaying: false,
        fallbackDuration: 245,
        onPlayToggle: vi.fn(),
        format: 'FLAC',
        speedAlways: true,
        media: true
      }
    });

    expect(body).toContain('data-mh-capsules');
    expect(body).toContain('flex-wrap');
    expect(body).toContain('min-w-0');
    expect(body).toContain('min-h-5');
  });
});

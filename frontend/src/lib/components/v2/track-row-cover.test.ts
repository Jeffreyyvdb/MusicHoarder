import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import TrackRowCover from '#lib/components/v2/TrackRowCover.svelte';

const BASE_PROPS = {
  artist: 'The Neon Echoes',
  title: 'Midnight Drive',
  coverUrl: '/api/covers/42'
};

describe('TrackRowCover', () => {
  it('renders a 48px cover with no overlay in the idle state', () => {
    const { body } = render(TrackRowCover, { props: BASE_PROPS });

    expect(body).toContain('width: 48px; height: 48px; border-radius: 6px;');
    expect(body).toContain('loading="lazy"');
    expect(body).not.toContain('bg-black/45');
    expect(body).not.toContain('mh-eq');
    expect(body).not.toContain('animate-spin');
  });

  it('renders the paused equalizer overlay when loaded is true and playing is false', () => {
    const { body } = render(TrackRowCover, {
      props: { ...BASE_PROPS, loaded: true, playing: false }
    });

    expect(body).toContain('rounded-[6px] bg-black/45 text-white');
    expect(body).toContain('aria-hidden="true"');
    expect(body).toContain('class="mh-eq"');
    expect(body).not.toContain('is-playing');
    expect(body).not.toContain('animate-spin');
  });

  it('renders the active playing equalizer overlay when loaded and playing are true', () => {
    const { body } = render(TrackRowCover, {
      props: { ...BASE_PROPS, loaded: true, playing: true }
    });

    expect(body).toContain('rounded-[6px] bg-black/45 text-white');
    expect(body).toContain('class="mh-eq is-playing"');
    expect(body.match(/<i><\/i>/g)).toHaveLength(3);
  });

  it('renders the loading spinner overlay when loading is true, even if loaded is also true', () => {
    const { body } = render(TrackRowCover, {
      props: { ...BASE_PROPS, loaded: true, playing: true, loading: true }
    });

    expect(body).toContain('rounded-[6px] bg-black/45 text-white');
    expect(body).toContain('aria-hidden="true"');
    expect(body).toContain('animate-spin');
    expect(body).toContain('size-4');
    expect(body).not.toContain('mh-eq');
  });

  it('forwards eager loading, coverClass, and fallbackUrl to Cover', () => {
    const { body } = render(TrackRowCover, {
      props: {
        artist: 'The Neon Echoes',
        title: 'Midnight Drive',
        coverUrl: null,
        fallbackUrl: '/api/covers/fallback',
        eager: true,
        coverClass: 'md:size-10!'
      }
    });

    expect(body).toContain('md:size-10!');
    expect(body).toContain('loading="eager"');
    expect(body).toContain('/api/covers/fallback');
  });
});

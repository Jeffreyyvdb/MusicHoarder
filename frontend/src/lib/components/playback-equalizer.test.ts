import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import PlaybackEqualizer from '#lib/components/PlaybackEqualizer.svelte';

describe('PlaybackEqualizer', () => {
  it('renders three decorative equalizer bars in the paused state by default', () => {
    const { body } = render(PlaybackEqualizer);

    expect(body).toContain('class="mh-eq"');
    expect(body).not.toContain('is-playing');
    expect(body).toContain('aria-hidden="true"');
    expect(body.match(/<i><\/i>/g)).toHaveLength(3);
  });

  it('adds is-playing when playing is true', () => {
    const { body } = render(PlaybackEqualizer, {
      props: { playing: true }
    });

    expect(body).toContain('class="mh-eq is-playing"');
    expect(body).toContain('aria-hidden="true"');
    expect(body.match(/<i><\/i>/g)).toHaveLength(3);
  });

  it('merges custom classes including CSS custom property overrides', () => {
    const { body } = render(PlaybackEqualizer, {
      props: {
        playing: true,
        class:
          'text-primary pointer-events-none [--mh-eq-bar-width:3px] [--mh-eq-height:14px] shrink-0'
      }
    });

    expect(body).toContain('mh-eq is-playing');
    expect(body).toContain('text-primary');
    expect(body).toContain('pointer-events-none');
    expect(body).toContain('[--mh-eq-bar-width:3px]');
    expect(body).toContain('[--mh-eq-height:14px]');
    expect(body).toContain('shrink-0');
  });
});

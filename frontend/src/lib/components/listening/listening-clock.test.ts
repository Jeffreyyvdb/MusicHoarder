import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import ListeningClock from './ListeningClock.svelte';

describe('ListeningClock', () => {
  it('strokes all 24 segments with --control-border, highlights peak with --foreground, and adds <title> tooltips', () => {
    const clock = Array.from({ length: 24 }, (_, h) =>
      h === 5 ? 100 : h === 6 ? 50 : h === 7 ? 1 : 0
    );
    const weekdays = [10, 20, 30, 40, 50, 15, 5];
    const { body } = render(ListeningClock, {
      props: { clock, weekdays, peakHour: 5 }
    });

    const paths = [...body.matchAll(/<path\b([^>]*)>([\s\S]*?)<\/path>/g)];
    expect(paths).toHaveLength(24);

    for (const [hour, match] of paths.entries()) {
      const attrs = match[1];
      const inner = match[2];
      const isPeak = hour === 5;
      expect(attrs).toContain(
        isPeak ? 'stroke="var(--foreground)"' : 'stroke="var(--control-border)"'
      );
      expect(attrs).toContain(isPeak ? 'stroke-width="2"' : 'stroke-width="1"');
      expect(attrs).not.toContain('NaN');

      const expectedStreams = clock[hour];
      const expectedTitle = `${String(hour).padStart(2, '0')}:00: ${expectedStreams} ${expectedStreams === 1 ? 'stream' : 'streams'}`;
      expect(inner).toContain(`<title>${expectedTitle}</title>`);
    }
  });

  it('renders 24 stroked baseline segments for an empty clock', () => {
    const { body } = render(ListeningClock, {
      props: { clock: new Array(24).fill(0), weekdays: new Array(7).fill(0) }
    });

    const paths = [...body.matchAll(/<path\b([^>]*)>([\s\S]*?)<\/path>/g)];
    expect(paths).toHaveLength(24);
    for (const match of paths) {
      expect(match[1]).toContain('stroke="var(--control-border)"');
      expect(match[1]).toContain('stroke-width="1"');
      expect(match[1]).not.toContain('NaN');
      expect(match[2]).toContain('<title>');
    }
  });
});

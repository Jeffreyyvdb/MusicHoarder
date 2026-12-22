import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { Badge } from '#lib/components/ui/badge/index.ts';
import AiLyricsBadge from './AiLyricsBadge.svelte';

describe('Badge srDescription and AiLyricsBadge accessibility', () => {
  it('renders srDescription as a trailing sr-only span without altering direct child icons', () => {
    const children = createRawSnippet(() => ({
      render: () => '<svg aria-hidden="true"></svg><span>Label</span>'
    }));
    const { body } = render(Badge, {
      props: {
        srDescription: '. Extra context',
        children
      }
    });

    expect(body).toContain('<span data-slot="badge"');
    expect(body).toContain('<svg aria-hidden="true"></svg>');
    expect(body).toContain('<span class="sr-only">. Extra context</span>');
    expect(body).not.toContain('aria-label=');
  });

  it('omits the sr-only span when srDescription is not provided', () => {
    const children = createRawSnippet(() => ({
      render: () => '<span>Plain</span>'
    }));
    const { body } = render(Badge, {
      props: { children }
    });

    expect(body).not.toContain('class="sr-only"');
  });

  it('AiLyricsBadge exposes visible label and sr-only detail without aria-label on a role-less span', () => {
    const { body } = render(AiLyricsBadge, {
      props: { provenance: 'AiEnhanced' }
    });

    expect(body).toContain('Lyrics synced by AI');
    expect(body).toContain(
      `<span class="sr-only">. These are the song's own lyrics. Only the timing was adjusted by AI, to line the words up with this recording.</span>`
    );
    expect(body).toContain(`title="These are the song's own lyrics.`);
    expect(body).toMatch(
      /title="These are the song's own lyrics\.[^"]*"><svg[^>]*aria-hidden="true"/
    );
    expect(body).not.toContain('aria-label=');
  });
});

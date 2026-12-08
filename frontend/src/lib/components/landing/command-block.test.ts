import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import CommandBlock from './CommandBlock.svelte';

describe('CommandBlock', () => {
  it('makes the scrollable command region focusable, named, and keyboard-visible', () => {
    const { body } = render(CommandBlock, {
      props: {
        text: 'docker compose up -d',
        label: 'docker-compose.yml'
      }
    });

    const preMatch = body.match(/<pre\b[^>]*>/);
    expect(preMatch).not.toBeNull();
    const preTag = preMatch![0];

    expect(preTag).toContain('tabindex="0"');
    expect(preTag).toContain('role="region"');
    expect(preTag).toContain('aria-label="docker-compose.yml command"');
    expect(preTag).toContain('data-scroll-x');
    expect(preTag).toContain('overflow-x-auto');
    expect(preTag).toContain('overflow-y-hidden');
    expect(preTag).toContain('focus-visible:outline-hidden');
    expect(preTag).toContain('focus-visible:ring-2');
    expect(preTag).toContain('focus-visible:ring-ring');
    expect(preTag).toContain('focus-visible:ring-inset');
  });

  it('uses the default label in the command region aria-label', () => {
    const { body } = render(CommandBlock, {
      props: { text: 'curl -fsSL https://example.com/install.sh | sh' }
    });

    expect(body).toContain('aria-label="your-server : ~ command"');
  });

  it('renders a persistent polite status live region and visible focus on copy button', () => {
    const { body } = render(CommandBlock, {
      props: {
        text: 'docker compose up -d',
        label: 'docker-compose.yml'
      }
    });

    const statusMatch = body.match(/<span\b[^>]*role="status"[^>]*>/);
    expect(statusMatch).not.toBeNull();
    const statusTag = statusMatch![0];

    expect(statusTag).toContain('class="sr-only"');
    expect(statusTag).toContain('aria-live="polite"');
    expect(statusTag).toContain('aria-atomic="true"');

    const buttonMatch = body.match(/<button\b[^>]*>/);
    expect(buttonMatch).not.toBeNull();
    const buttonTag = buttonMatch![0];

    expect(buttonTag).toContain('focus-visible:outline-hidden');
    expect(buttonTag).toContain('focus-visible:ring-2');
    expect(buttonTag).toContain('focus-visible:ring-ring');
    expect(body).toContain('aria-hidden="true"');
  });
});

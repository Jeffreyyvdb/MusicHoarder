import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import ChatComposerField from './ChatComposerField.svelte';

describe('ChatComposerField', () => {
  it('renders a standalone pill surface with full-strength 2px focus ring and default attributes', () => {
    const { body } = render(ChatComposerField, {
      props: {
        surface: 'pill',
        'aria-label': 'Message',
        placeholder: 'Message'
      }
    });

    expect(body).toContain('data-slot="chat-composer-field"');
    expect(body).toContain('data-surface="pill"');
    expect(body).toContain('maxlength="4000"');
    expect(body).toContain('autocapitalize="sentences"');
    expect(body).toContain('text-[16px]');
    expect(body).toContain('bg-secondary');
    expect(body).toContain('focus-visible:ring-ring');
    expect(body).toContain('focus-visible:ring-2');
    expect(body).not.toContain('focus-visible:ring-ring/50');
  });

  it('delegates focus ring to the parent container on glass surfaces', () => {
    const { body } = render(ChatComposerField, {
      props: {
        surface: 'glass',
        'aria-label': 'Message'
      }
    });

    expect(body).toContain('data-surface="glass"');
    expect(body).toContain('bg-transparent');
    expect(body).toContain('focus-visible:ring-0');
    expect(body).toContain('text-[16px]');
    expect(body).not.toContain('focus-visible:ring-ring');
  });

  it('delegates focus ring to the enclosing GroupedList.Row on grouped surfaces', () => {
    const { body } = render(ChatComposerField, {
      props: {
        surface: 'grouped',
        rows: 2,
        'aria-label': 'Message'
      }
    });

    expect(body).toContain('data-surface="grouped"');
    expect(body).toContain('bg-transparent');
    expect(body).toContain('focus-visible:ring-0');
    expect(body).toContain('rows="2"');
    expect(body).toContain('text-[16px]');
    expect(body).not.toContain('focus-visible:ring-ring');
  });
});

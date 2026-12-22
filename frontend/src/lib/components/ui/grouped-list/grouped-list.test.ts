import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import * as GroupedList from './index.ts';

const emptySnippet = createRawSnippet(() => ({
  render: () => '<span>Row content</span>'
}));

describe('GroupedList.Row', () => {
  it('applies container focus-visible and aria-invalid inset ring classes for descendant inputs and textareas', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        children: emptySnippet
      }
    });

    const decoded = body.replaceAll('&quot;', '"');
    expect(decoded).toContain('data-slot="grouped-list-row"');
    expect(decoded).toContain('has-[:is(input,textarea):focus-visible]:ring-ring');
    expect(decoded).toContain('has-[:is(input,textarea):focus-visible]:ring-2');
    expect(decoded).toContain('has-[:is(input,textarea):focus-visible]:ring-inset');
    expect(decoded).toContain(
      'has-[:is(input,textarea)[aria-invalid="true"]]:ring-ring-destructive'
    );
    expect(decoded).toContain('has-[:is(input,textarea)[aria-invalid="true"]]:ring-1');
    expect(decoded).toContain('has-[:is(input,textarea)[aria-invalid="true"]]:ring-inset');
    expect(decoded).toContain(
      'has-[:is(input,textarea)[aria-invalid="true"]:focus-visible]:ring-ring'
    );
    expect(decoded).not.toContain(
      'has-[:is(input,textarea)[aria-invalid="true"]]:ring-destructive'
    );
    expect(decoded).not.toMatch(/aria-invalid[^\s"']*:(?:border|ring)-[^\s"']*\/[\d[]/);
  });

  it('omits aria-expanded and aria-controls when disclosure is not provided', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        label: 'Plain action',
        onclick: () => {}
      }
    });

    expect(body).not.toContain('aria-expanded=');
    expect(body).not.toContain('aria-controls=');
  });

  it('emits aria-expanded="false" and omits aria-controls when disclosure is collapsed', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        label: 'Technical details',
        onclick: () => {},
        disclosure: { open: false, controls: 'tech-details-panel' }
      }
    });

    expect(body).toContain('aria-expanded="false"');
    expect(body).not.toContain('aria-controls=');
  });

  it('emits aria-expanded="true" and aria-controls when disclosure is expanded', () => {
    const { body } = render(GroupedList.Row, {
      props: {
        label: 'Technical details',
        onclick: () => {},
        disclosure: { open: true, controls: 'tech-details-panel' }
      }
    });

    expect(body).toContain('aria-expanded="true"');
    expect(body).toContain('aria-controls="tech-details-panel"');
  });
});

describe('GroupedList.Section', () => {
  it('renders a plain muted footer by default without role or id', () => {
    const { body } = render(GroupedList.Section, {
      props: {
        footer: 'Helper text',
        children: emptySnippet
      }
    });

    expect(body).toContain('Helper text');
    expect(body).toContain('text-muted-foreground');
    expect(body).not.toContain('role="alert"');
    expect(body).not.toContain('role="status"');
  });

  it('renders footerId and alert semantics with destructive text when footerRole is alert', () => {
    const { body } = render(GroupedList.Section, {
      props: {
        footer: 'Name already taken',
        footerId: 'playlist-name-error',
        footerRole: 'alert',
        children: emptySnippet
      }
    });

    expect(body).toContain('id="playlist-name-error"');
    expect(body).toContain('role="alert"');
    expect(body).toContain('text-destructive-text');
    expect(body).toContain('Name already taken');
  });

  it('renders status semantics with muted text when footerRole is status', () => {
    const { body } = render(GroupedList.Section, {
      props: {
        footer: 'Saved changes',
        footerId: 'section-status',
        footerRole: 'status',
        children: emptySnippet
      }
    });

    expect(body).toContain('id="section-status"');
    expect(body).toContain('role="status"');
    expect(body).toContain('text-muted-foreground');
    expect(body).toContain('Saved changes');
  });
});
